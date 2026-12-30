using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Employments;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Employments;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Employments.BulkUpdates;

/// <summary>
/// Bulk update of one assignment or job field across a selected set of employees (slice S1.73a instalment 2; FR-HRM-EMP-12, R-955, FR-XM-28, FR-XM-32): the batch is previewed as it
/// is made, held for a second person under document type <c>hrm.bulk_update</c>, applied in chunks and rolled back by corrective events. Every change is an employment event
/// written by the employment service for the person (so the permission, the data scope, the impact check, the strength rule and every other rule of a single change hold for each),
/// never a direct edit. The batch's approval stands for each person's approval of a kind in <c>hrm.employment_events.approval_kinds</c> (review S1.73a M1, ruling R-1350): its
/// creator, its requester and every person it changes are subjects of that approval and never approve it (FR-XM-32). A rollback waits for its own approval (document type
/// <c>hrm.bulk_update_rollback</c>) and puts back the value each change replaced when it was applied (review S1.73a M2). At most 5,000 people.
/// </summary>
internal sealed class BulkUpdateService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    IWorkflowService workflow,
    IEmploymentService employments,
    EmploymentApplier applier,
    BatchApproval batchApproval,
    Erp.Kernel.Contracts.Metadata.IOptionListReader optionLists) : IBulkUpdateService
{
    private const int DefaultChunk = 100;
    private const int MaxChunk = 500;
    private const int ReasonLength = 500;
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    private DbContextScopeSource Source => new(db);

    // ================================================================== create (the preview)

    public async Task<PeopleResult> CreateAsync(BulkUpdateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(EmploymentPermissions.BulkUpdatesCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request.CompanyId is null)
        {
            errors["companyId"] = [PersonService.Required];
        }

        var field = BulkUpdateRules.FieldOf(request.Field);
        if (field is null)
        {
            errors["field"] = [request.Field is null ? PersonService.Required : BulkUpdateRules.UnknownField];
        }

        var clear = request.Clear == true;
        string? value = null;
        if (field is not null)
        {
            if (clear)
            {
                if (!field.Clearable)
                {
                    errors["clear"] = [BulkUpdateRules.NotClearable];
                }
            }
            else
            {
                var (text, error) = BulkUpdateRules.Parse(field, request.Value);
                if (error is not null)
                {
                    errors["value"] = [error];
                }

                value = text;
            }
        }

        if (!BulkUpdateRules.IsKind(request.Kind))
        {
            errors["kind"] = [request.Kind is null ? PersonService.Required : BulkUpdateRules.BadKind];
        }
        else if (!await EmploymentKinds.IsReasonAsync(optionLists, request.Kind!, request.ReasonCode, cancellationToken).ConfigureAwait(false))
        {
            errors["reasonCode"] = [request.ReasonCode is null ? PersonService.Required : PersonService.UnknownCode];
        }

        if (request.EffectiveDate is null)
        {
            errors["effectiveDate"] = [PersonService.Required];
        }

        var reason = request.Reason?.Trim();
        if (reason is { Length: > ReasonLength })
        {
            errors["reason"] = [PersonService.TooLong];
        }

        if (request.Selection is not { Mode: "list" or "filter" } selection)
        {
            errors["selection"] = [BulkUpdateRules.BadSelection];
        }
        else if ((selection.Mode == "list" && (selection.Ids is null || selection.Ids.Count == 0)) || (selection.Mode == "filter" && (selection.Filter is null || BulkUpdateRules.IsEmpty(selection.Filter))))
        {
            errors["selection"] = [BulkUpdateRules.NoneSelected];
        }
        else if (selection.Mode == "list" && selection.Ids!.Count > BulkUpdateRules.MaxRows)
        {
            errors["selection"] = [BulkUpdateRules.TooMany];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var company = request.CompanyId!.Value;
        if (await ClosedAsync(field!, request.Selection!, company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(FieldShaping.NotEditable);
        }

        var date = request.EffectiveDate!.Value;
        var kind = request.Kind!;

        var found = await FindAsync(company, date, request.Selection!, cancellationToken).ConfigureAwait(false);
        if (found.Count == 0)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["selection"] = [BulkUpdateRules.NoneSelected] });
        }

        if (found.Count > BulkUpdateRules.MaxRows)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["selection"] = [BulkUpdateRules.TooMany] });
        }

        var now = clock.UtcNow;
        var batch = new BulkUpdate
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = company,
            FieldCode = field!.Code,
            NewValue = clear ? string.Empty : value!,
            ClearValue = clear,
            Kind = kind,
            ReasonCode = request.ReasonCode!,
            EffectiveDate = date,
            Reason = string.IsNullOrEmpty(reason) ? null : reason,
            Selection = JsonSerializer.SerializeToDocument(request.Selection, JsonSerializerOptions.Web),
            Status = BulkUpdateRules.StatusDraft,
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
            RowVersion = 1,
        };
        if (!await scope.AllowsAsync(batch, BulkUpdateAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        // A pay group of another company or a switched-off one is refused here, not once per person after somebody approved it (S1.87b, R-2590).
        if (field.Code == BulkUpdateRules.PayGroupCode && !clear)
        {
            var group = Guid.Parse(value!);
            if (!await db.Set<PayGroup>().AsNoTracking().AnyAsync(g => g.Id == group && g.CompanyId == company && g.IsActive && !g.IsDeleted, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["value"] = [BulkUpdateRules.PayGroupNotFound] });
            }
        }

        var items = new List<BulkUpdateItem>(found.Count);
        var paidElsewhere = field.Code == BulkUpdateRules.PayGroupCode && !clear ? await BulkPaidDays.PaidElsewhereAsync(db, found.ToDictionary(f => f.Employment.Id, _ => Guid.Parse(value!)), date, kind, clock.UtcNow, cancellationToken).ConfigureAwait(false) : [];
        foreach (var (employment, assignment) in found)
        {
            var oldValue = assignment is null ? null : BulkUpdateRules.ValueOf(field, assignment);
            var (outcome, message) = BulkUpdateRules.Classify(CurrentStatuses.Contains(employment.Status), employment.JoiningDate, date, assignment is not null, oldValue, clear ? null : value);
            DateOnly? possible = outcome == BulkUpdateRules.Planned && paidElsewhere.TryGetValue(employment.Id, out var first) ? first : null;
            if (possible is not null)
            {
                (outcome, message) = (BulkUpdateRules.Blocked, PayGroupMoveRules.PaidElsewhere);
            }

            items.Add(new BulkUpdateItem
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = company,
                BulkUpdateId = batch.Id,
                EmploymentId = employment.Id,
                OldValue = oldValue,
                NewValue = clear ? null : value,
                Status = outcome,
                Message = message,
                PossibleFrom = possible,
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
                RowVersion = 1,
            });
        }

        batch.PlannedCount = items.Count(i => i.Status == BulkUpdateRules.Planned);
        batch.UnchangedCount = items.Count(i => i.Status == BulkUpdateRules.Unchanged);
        batch.BlockedCount = items.Count(i => i.Status == BulkUpdateRules.Blocked);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            db.Add(batch);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            db.AddRange(items);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }

        return new PeopleResult(PeopleOutcome.Created, Body: View(batch, items.Where(i => i.Status == BulkUpdateRules.Blocked).Take(50)));
    }

    // ================================================================== submit and cancel

    public async Task<PeopleResult> SubmitAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(EmploymentPermissions.BulkUpdatesCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var batch = await db.Set<BulkUpdate>().FirstOrDefaultAsync(b => b.Id == id, cancellationToken).ConfigureAwait(false);
        if (batch is null || !await scope.AllowsActionAsync(batch, BulkUpdateAccess.Scope, EmploymentPermissions.BulkUpdatesCreate, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (batch.Status != BulkUpdateRules.StatusDraft)
        {
            return PeopleResult.Conflict(BulkUpdateRules.NotDraft);
        }

        if (batch.PlannedCount == 0)
        {
            return PeopleResult.Conflict(BulkUpdateRules.NothingToApply);
        }

        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["company"] = JsonSerializer.SerializeToElement(batch.CompanyId.ToString()),
                ["effective_date"] = JsonSerializer.SerializeToElement(batch.EffectiveDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                ["field"] = JsonSerializer.SerializeToElement(batch.FieldCode),
                ["kind"] = JsonSerializer.SerializeToElement(batch.Kind),
                ["people"] = JsonSerializer.SerializeToElement(batch.PlannedCount.ToString(CultureInfo.InvariantCulture)),
            };
            // Everybody the batch changes and whoever made it are subjects of the approval: none of them can approve it (FR-XM-32; review S1.73a L8, the maker may not be the requester).
            var subjects = await SubjectsAsync(batch, BulkUpdateRules.Planned, cancellationToken).ConfigureAwait(false);
            var started = await workflow.StartAsync(new WorkflowStartRequest(BulkUpdateRules.DocumentType, batch.Id, batch.CompanyId, subjects, values), db.Database.CurrentTransaction!.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
            PersonMerger.Touch(db, batch, batch.RowVersion, clock.UtcNow, actor.UserId);
            batch.Status = BulkUpdateRules.StatusPending;
            batch.WorkflowInstanceId = started.InstanceId;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Pending, Body: new { id = batch.Id, status = batch.Status, instanceId = started.InstanceId, rowVersion = batch.RowVersion });
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey, ex.Details.Count == 0 ? null : new Dictionary<string, object?> { ["details"] = ex.Details });
        }
    }

    public async Task<PeopleResult> CancelAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(EmploymentPermissions.BulkUpdatesCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var batch = await db.Set<BulkUpdate>().FirstOrDefaultAsync(b => b.Id == id, cancellationToken).ConfigureAwait(false);
        if (batch is null || !await scope.AllowsActionAsync(batch, BulkUpdateAccess.Scope, EmploymentPermissions.BulkUpdatesCreate, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (batch.Status is not (BulkUpdateRules.StatusDraft or BulkUpdateRules.StatusApproved) || batch.AppliedCount + batch.FailedCount > 0)
        {
            return PeopleResult.Conflict(BulkUpdateRules.NotDraft);
        }

        PersonMerger.Touch(db, batch, batch.RowVersion, clock.UtcNow, actor.UserId);
        batch.Status = BulkUpdateRules.StatusCancelled;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: View(batch, []));
    }

    // ================================================================== apply

    public async Task<PeopleResult> ApplyAsync(Guid id, BulkApplyRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(EmploymentPermissions.BulkUpdatesApply, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var batch = await db.Set<BulkUpdate>().AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, cancellationToken).ConfigureAwait(false);
        if (batch is null || !await scope.AllowsActionAsync(batch, BulkUpdateAccess.Scope, EmploymentPermissions.BulkUpdatesApply, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (batch.Status is not (BulkUpdateRules.StatusApproved or BulkUpdateRules.StatusApplying) || batch.WorkflowInstanceId is not { } approval)
        {
            return PeopleResult.Conflict(BulkUpdateRules.NotApproved);
        }

        // One call at a time works on a batch (review S1.73a L1): a second one answers 409 instead of failing half way.
        var held = await BatchLock.TakeAsync(db, BulkUpdateRules.DocumentType, id, cancellationToken).ConfigureAwait(false);
        if (held is null)
        {
            return PeopleResult.Conflict(BatchLock.Busy);
        }

        await using (held)
        {
            try
            {
                return await ApplyChunkAsync(batch, approval, request, cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateConcurrencyException)
            {
                db.ChangeTracker.Clear();
                return PeopleResult.Conflict(BatchLock.Busy);
            }
        }
    }

    private async Task<PeopleResult> ApplyChunkAsync(BulkUpdate batch, Guid approval, BulkApplyRequest request, CancellationToken cancellationToken)
    {
        var id = batch.Id;
        var field = BulkUpdateRules.FieldOf(batch.FieldCode)!;
        var chunk = Math.Clamp(request.Limit ?? DefaultChunk, 1, MaxChunk);
        await SetStatusAsync(id, BulkUpdateRules.StatusApplying, cancellationToken).ConfigureAwait(false);
        var itemIds = await db.Set<BulkUpdateItem>().AsNoTracking().Where(i => i.BulkUpdateId == id && i.Status == BulkUpdateRules.Planned).OrderBy(i => i.Id).Select(i => i.Id).Take(chunk).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var itemId in itemIds)
        {
            db.ChangeTracker.Clear();
            var item = await db.Set<BulkUpdateItem>().FirstAsync(i => i.Id == itemId, cancellationToken).ConfigureAwait(false);
            var marker = Marker(id);
            var done = await db.Set<EmploymentEvent>().AsNoTracking().Where(e => e.EmploymentId == item.EmploymentId && e.Notes == marker && e.Status != "cancelled").Select(e => (Guid?)e.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (done is { } existing)
            {
                await FinishItemAsync(item, BulkUpdateRules.Applied, null, existing, null, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == item.EmploymentId, cancellationToken).ConfigureAwait(false);
            if (employment is null)
            {
                await FinishItemAsync(item, BulkUpdateRules.Failed, "errors.data.not_found", null, null, cancellationToken).ConfigureAwait(false);
                continue;
            }

            // The present value, read after the employment's row version and before the change is written: the page shows it and a rollback puts it back (review S1.73a M2). Recorded
            // once: a retried apply keeps the first reading.
            var before = await AssignmentOnAsync(item.EmploymentId, batch.EffectiveDate, cancellationToken).ConfigureAwait(false);
            var replaced = before is null ? null : BulkUpdateRules.ValueOf(field, before);
            if (item.ReplacedAt is null)
            {
                PersonMerger.Touch(db, item, item.RowVersion, clock.UtcNow, actor.UserId);
                item.ReplacedValue = replaced;
                item.ReplacedAt = clock.UtcNow;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                db.ChangeTracker.Clear();
                item = await db.Set<BulkUpdateItem>().FirstAsync(i => i.Id == itemId, cancellationToken).ConfigureAwait(false);
            }

            if (before is not null && BulkUpdateRules.Same(replaced, batch.ClearValue ? null : batch.NewValue))
            {
                await FinishItemAsync(item, BulkUpdateRules.Unchanged, null, null, null, cancellationToken).ConfigureAwait(false);
                continue;
            }

            // The approval covers the change the approver saw, from this value to that one (R-1350, R-2630): whoever has another value by now is left alone and listed.
            if (!BulkUpdateRules.Same(replaced, item.OldValue))
            {
                await FinishItemAsync(item, BulkUpdateRules.Failed, BulkUpdateRules.ChangedSinceDraft, null, null, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var change = new EmploymentChangeRequest
            {
                Kind = batch.Kind,
                ReasonCode = batch.ReasonCode,
                EffectiveDate = batch.EffectiveDate,
                Notes = marker,
                Assignment = BulkUpdateRules.Assignment(field, batch.NewValue, batch.ClearValue),
                RowVersion = employment.RowVersion,
            };
            PeopleResult result;
            using (batchApproval.Begin(batch.Kind, item.EmploymentId, approval))
            {
                result = await employments.RecordChangeAsync(item.EmploymentId, change, cancellationToken).ConfigureAwait(false);
            }

            db.ChangeTracker.Clear();
            item = await db.Set<BulkUpdateItem>().FirstAsync(i => i.Id == itemId, cancellationToken).ConfigureAwait(false);
            if (result.Outcome is PeopleOutcome.Created or PeopleOutcome.Done)
            {
                await FinishItemAsync(item, BulkUpdateRules.Applied, null, EventIdOf(result), null, cancellationToken).ConfigureAwait(false);
            }
            else if (result.Outcome == PeopleOutcome.Pending)
            {
                await FinishItemAsync(item, BulkUpdateRules.Failed, BulkUpdateRules.ItemWaitingApproval, EventIdOf(result), null, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await FinishItemAsync(item, BulkUpdateRules.Failed, MessageOf(result), null, null, cancellationToken, PossibleFromOf(result)).ConfigureAwait(false);
            }
        }

        return await ProgressAsync(id, applying: true, cancellationToken).ConfigureAwait(false);
    }

    // ================================================================== rollback

    public async Task<PeopleResult> RollbackAsync(Guid id, BulkRollbackRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(EmploymentPermissions.BulkUpdatesApply, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var batch = await db.Set<BulkUpdate>().AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, cancellationToken).ConfigureAwait(false);
        if (batch is null || !await scope.AllowsActionAsync(batch, BulkUpdateAccess.Scope, EmploymentPermissions.BulkUpdatesApply, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        return batch.Status switch
        {
            BulkUpdateRules.StatusApplied => await AskRollbackAsync(batch, request, cancellationToken).ConfigureAwait(false),
            BulkUpdateRules.StatusRollbackPending => PeopleResult.Conflict(BulkUpdateRules.RollbackWaiting),
            BulkUpdateRules.StatusRollbackApproved or BulkUpdateRules.StatusRollingBack => await RunRollbackAsync(batch, request, cancellationToken).ConfigureAwait(false),
            _ => PeopleResult.Conflict(BulkUpdateRules.NotApplied),
        };
    }

    /// <summary>
    /// The request for a rollback (review S1.73a M2, R-1351): its reason code and date are checked and kept on the batch, and it waits for a second person under document type
    /// <c>hrm.bulk_update_rollback</c>, with the people it would change, the batch's creator and the requester as subjects (FR-XM-32). Nothing is changed until it is approved.
    /// </summary>
    private async Task<PeopleResult> AskRollbackAsync(BulkUpdate batch, BulkRollbackRequest request, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var reasonCode = request.ReasonCode;
        if (reasonCode is null || !await EmploymentKinds.IsReasonAsync(optionLists, batch.Kind, reasonCode, cancellationToken).ConfigureAwait(false))
        {
            errors["reasonCode"] = [reasonCode is null ? PersonService.Required : PersonService.UnknownCode];
        }

        var today = await applier.TodayAsync(batch.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var effective = request.EffectiveDate ?? today;
        if (effective < batch.EffectiveDate)
        {
            errors["effectiveDate"] = [BulkUpdateRules.RollbackBeforeEffective];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var row = await db.Set<BulkUpdate>().FirstAsync(b => b.Id == batch.Id, cancellationToken).ConfigureAwait(false);
            if (row.Status != BulkUpdateRules.StatusApplied)
            {
                return PeopleResult.Conflict(BulkUpdateRules.NotApplied);
            }

            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["company"] = JsonSerializer.SerializeToElement(row.CompanyId.ToString()),
                ["effective_date"] = JsonSerializer.SerializeToElement(effective.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                ["field"] = JsonSerializer.SerializeToElement(row.FieldCode),
                ["kind"] = JsonSerializer.SerializeToElement(row.Kind),
                ["people"] = JsonSerializer.SerializeToElement(row.AppliedCount.ToString(CultureInfo.InvariantCulture)),
            };
            // Said before anybody approves: on a day payroll of the group they are in now covers, nobody could go back to another one, and the approved day is fixed (R-2635).
            if (await BulkPaidDays.BackPossibleFromAsync(db, row, effective, today, clock.UtcNow, cancellationToken).ConfigureAwait(false) is { } possibleFrom)
            {
                return PeopleResult.Conflict(PayGroupMoveRules.PaidElsewhere, new Dictionary<string, object?> { [PayGroupMoveRules.PossibleFrom] = possibleFrom });
            }

            var subjects = await SubjectsAsync(row, BulkUpdateRules.Applied, cancellationToken).ConfigureAwait(false);
            var started = await workflow.StartAsync(new WorkflowStartRequest(BulkUpdateRules.RollbackDocumentType, row.Id, row.CompanyId, subjects, values), db.Database.CurrentTransaction!.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
            PersonMerger.Touch(db, row, row.RowVersion, clock.UtcNow, actor.UserId);
            row.Status = BulkUpdateRules.StatusRollbackPending;
            row.RollbackReasonCode = reasonCode;
            row.RollbackEffectiveDate = effective;
            row.RollbackInstanceId = started.InstanceId;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Pending, Body: new { id = row.Id, status = row.Status, instanceId = started.InstanceId, rowVersion = row.RowVersion });
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey, ex.Details.Count == 0 ? null : new Dictionary<string, object?> { ["details"] = ex.Details });
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(BatchLock.Busy);
        }
    }

    /// <summary>
    /// An approved rollback, a chunk at a time, with the reason code and date that were approved (review S1.73a M2): each person whose field still has the batch's value gets a
    /// corrective event that puts back the value the change replaced when it was applied; a person changed again since is left alone and listed. Whoever cannot be changed back now
    /// (an unfinished payroll, say) stays open with the reason for another try, and the batch is rolled back only when nobody is left (R-2631).
    /// </summary>
    private async Task<PeopleResult> RunRollbackAsync(BulkUpdate batch, BulkRollbackRequest request, CancellationToken cancellationToken)
    {
        // A rollback begun before review S1.73a M2 (status rolling_back, no rollback approval) finishes under the batch's own approval.
        if (batch.RollbackReasonCode is not { } reasonCode || batch.RollbackEffectiveDate is not { } effective || (batch.RollbackInstanceId ?? batch.WorkflowInstanceId) is not { } approval)
        {
            return PeopleResult.Conflict(BulkUpdateRules.NotApplied);
        }

        if (request.EffectiveDate is { } asked && asked != effective)
        {
            return PeopleResult.Conflict(BulkUpdateRules.RollbackDayFixed, new Dictionary<string, object?> { ["effectiveDate"] = effective }); // never ignored without a word (R-2635)
        }

        var held = await BatchLock.TakeAsync(db, BulkUpdateRules.DocumentType, batch.Id, cancellationToken).ConfigureAwait(false);
        if (held is null)
        {
            return PeopleResult.Conflict(BatchLock.Busy);
        }

        await using (held)
        {
            try
            {
                return await RollbackChunkAsync(batch, reasonCode, effective, approval, request, cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateConcurrencyException)
            {
                db.ChangeTracker.Clear();
                return PeopleResult.Conflict(BatchLock.Busy);
            }
        }
    }

    private async Task<PeopleResult> RollbackChunkAsync(BulkUpdate batch, string reasonCode, DateOnly effective, Guid approval, BulkRollbackRequest request, CancellationToken cancellationToken)
    {
        var id = batch.Id;
        var today = await applier.TodayAsync(batch.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var field = BulkUpdateRules.FieldOf(batch.FieldCode)!;
        var chunk = Math.Clamp(request.Limit ?? DefaultChunk, 1, MaxChunk);
        await SetStatusAsync(id, BulkUpdateRules.StatusRollingBack, cancellationToken).ConfigureAwait(false);

        var itemIds = await db.Set<BulkUpdateItem>().AsNoTracking().Where(i => i.BulkUpdateId == id && i.Status == BulkUpdateRules.Applied)
            .OrderBy(i => i.UpdatedAt).ThenBy(i => i.RowVersion).ThenBy(i => i.Id).Select(i => i.Id).Take(chunk).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var itemId in itemIds)
        {
            db.ChangeTracker.Clear();
            var item = await db.Set<BulkUpdateItem>().FirstAsync(i => i.Id == itemId, cancellationToken).ConfigureAwait(false);

            // A person whose field was changed again since is left alone and listed: the value on the day it would go back, or now, is not the one this batch wrote.
            var current = await AssignmentOnAsync(item.EmploymentId, effective > today ? effective : today, cancellationToken).ConfigureAwait(false);
            var then = effective < today ? await AssignmentOnAsync(item.EmploymentId, effective, cancellationToken).ConfigureAwait(false) : current;
            if (current is null || then is null || !BulkUpdateRules.Same(BulkUpdateRules.ValueOf(field, current), item.NewValue) || !BulkUpdateRules.Same(BulkUpdateRules.ValueOf(field, then), item.NewValue))
            {
                await FinishItemAsync(item, BulkUpdateRules.ChangedSince, BulkUpdateRules.ChangedSinceMessage, null, null, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (BulkUpdateRules.Restore(field, BulkUpdateRules.RestoreValue(item.ReplacedAt, item.ReplacedValue, item.OldValue)) is not { } restore)
            {
                await FinishItemAsync(item, BulkUpdateRules.RollbackFailed, BulkUpdateRules.NoOldValue, null, null, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == item.EmploymentId, cancellationToken).ConfigureAwait(false);
            if (employment is null)
            {
                await FinishItemAsync(item, BulkUpdateRules.RollbackFailed, "errors.data.not_found", null, null, cancellationToken).ConfigureAwait(false);
                continue;
            }

            PeopleResult result;
            using (batchApproval.Begin(batch.Kind, item.EmploymentId, approval))
            {
                result = await employments.RecordChangeAsync(item.EmploymentId, new EmploymentChangeRequest
                {
                    Kind = batch.Kind,
                    ReasonCode = reasonCode,
                    EffectiveDate = effective,
                    Notes = Marker(id, rollback: true),
                    Assignment = restore,
                    RowVersion = employment.RowVersion,
                }, cancellationToken).ConfigureAwait(false);
            }

            db.ChangeTracker.Clear();
            item = await db.Set<BulkUpdateItem>().FirstAsync(i => i.Id == itemId, cancellationToken).ConfigureAwait(false);
            if (result.Outcome is PeopleOutcome.Created or PeopleOutcome.Done)
            {
                await FinishItemAsync(item, BulkUpdateRules.RolledBack, null, null, EventIdOf(result), cancellationToken).ConfigureAwait(false);
            }
            else if (result.Outcome == PeopleOutcome.Pending)
            {
                await FinishItemAsync(item, BulkUpdateRules.RollbackFailed, BulkUpdateRules.ItemWaitingApproval, null, EventIdOf(result), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await FinishItemAsync(item, BulkUpdateRules.Applied, MessageOf(result), null, null, cancellationToken, PossibleFromOf(result)).ConfigureAwait(false);
            }
        }

        return await ProgressAsync(id, applying: false, cancellationToken).ConfigureAwait(false);
    }

    // ================================================================== helpers

    private static string Marker(Guid id, bool rollback = false) => (rollback ? "bulk-rollback:" : "bulk:") + id.ToString("N");

    /// <summary>The users of the people whose items have the outcome, and the batch's creator: the subjects of its approvals, who never decide them (FR-XM-32).</summary>
    private async Task<List<Guid>> SubjectsAsync(BulkUpdate batch, string outcome, CancellationToken ct)
    {
        var subjects = await (from i in db.Set<BulkUpdateItem>().AsNoTracking()
                              join p in db.Set<Employment>().AsNoTracking() on i.EmploymentId equals p.Id
                              join e in db.Set<Employment>().AsNoTracking() on p.PersonId equals e.PersonId // every sign-in of the person, whichever employment the batch changes
                              where i.BulkUpdateId == batch.Id && i.Status == outcome && e.UserRef != null
                              select e.UserRef!.Value).Distinct().ToListAsync(ct).ConfigureAwait(false);
        if (!subjects.Contains(batch.CreatedBy))
        {
            subjects.Add(batch.CreatedBy);
        }

        return subjects;
    }

    /// <summary>
    /// Whether the change sets, or the filter picks people by, a field of the job that the customer classed and the caller may not read for everybody (R-3202): who is found, and who already has the value, would
    /// say what the field holds.
    /// </summary>
    private async Task<bool> ClosedAsync(BulkField field, BulkSelection selection, Guid company, CancellationToken ct)
    {
        var closed = await fields.ClosedAsync(EmploymentAssignmentAccess.Fields, EmploymentAssignmentAccess.Scope.IsScoped, company, ct).ConfigureAwait(false);
        var f = selection.Mode == "filter" ? selection.Filter : null;
        (string Column, bool Asked)[] picks = [("org_unit_id", f?.OrgUnitId is not null), ("branch_id", f?.BranchId is not null), ("location_id", f?.LocationId is not null), ("position_id", f?.PositionId is not null),
            ("grade_id", f?.GradeId is not null), ("manager_employment_id", f?.ManagerEmploymentId is not null), (BulkUpdateRules.PayGroupCode, f?.WithoutPayGroup is not null)];
        return closed.Contains(field.Code) || picks.Any(p => p.Asked && closed.Contains(p.Column));
    }

    /// <summary>
    /// The people of the selection with their assignment in force on the date: a list (those the caller may read) or a filter over the company's current employees. Whoever joins after the date is found by the
    /// job details of the joining day, so the batch names them instead of leaving them out (R-2591, R-2633).
    /// </summary>
    private async Task<List<(Employment Employment, AssignmentValues? Assignment)>> FindAsync(Guid company, DateOnly date, BulkSelection selection, CancellationToken ct)
    {
        var query = db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == company);
        if (selection.Mode == "list")
        {
            var ids = selection.Ids!.Distinct().ToList();
            query = query.Where(e => ids.Contains(e.Id));
        }
        else
        {
            // In the database, so the limit counts the people found and nobody behind the first ones is missed (S1.87b, R-2593).
            var f = selection.Filter!;
            var type = f.EmployeeType?.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal); // a code, in any case
            var matching = db.Set<EmploymentAssignment>().Where(a => (f.OrgUnitId == null || a.OrgUnitId == f.OrgUnitId) && (f.BranchId == null || a.BranchId == f.BranchId) && (f.LocationId == null || a.LocationId == f.LocationId)
                && (f.PositionId == null || a.PositionId == f.PositionId) && (f.GradeId == null || a.GradeId == f.GradeId) && (f.ManagerEmploymentId == null || a.ManagerEmploymentId == f.ManagerEmploymentId)
                && (f.WithoutPayGroup != true || a.PayGroupId == null));
            query = query.Where(e => CurrentStatuses.Contains(e.Status) && (string.IsNullOrEmpty(type) || EF.Functions.ILike(e.EmployeeType, type))
                && matching.Any(a => a.EmploymentId == e.Id && a.ValidFrom <= (e.JoiningDate > date ? e.JoiningDate : date) && (a.ValidTo == null || a.ValidTo > (e.JoiningDate > date ? e.JoiningDate : date))));
        }

        query = await scope.ApplyAsync(query, EmploymentAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var people = await query.OrderBy(e => e.EmployeeNo).Take(BulkUpdateRules.MaxRows + 1).ToListAsync(ct).ConfigureAwait(false);
        var ids2 = people.Select(e => e.Id).ToList();
        var rows = await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => ids2.Contains(a.EmploymentId) && (a.ValidTo == null || a.ValidTo > date)).ToListAsync(ct).ConfigureAwait(false);
        var byEmployment = rows.ToLookup(a => a.EmploymentId);
        var result = new List<(Employment, AssignmentValues?)>(people.Count);
        foreach (var e in people)
        {
            var day = e.JoiningDate > date ? e.JoiningDate : date;
            var values = byEmployment[e.Id].Where(a => a.ValidFrom <= day && (a.ValidTo is null || a.ValidTo > day)).MaxBy(a => a.ValidFrom) is { } row ? ToValues(row) : null;
            if (selection.Mode == "filter" && (values is null || !BulkUpdateRules.Matches(selection.Filter!, values, e.EmployeeType)))
            {
                continue;
            }

            result.Add((e, values));
        }

        return result;
    }

    private async Task<AssignmentValues?> AssignmentOnAsync(Guid employmentId, DateOnly date, CancellationToken ct)
    {
        var row = await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => a.EmploymentId == employmentId && a.ValidFrom <= date && (a.ValidTo == null || a.ValidTo > date))
            .OrderByDescending(a => a.ValidFrom).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return row is null ? null : ToValues(row);
    }

    private static AssignmentValues ToValues(EmploymentAssignment a) => new(a.OrgUnitId, a.BranchId, a.LocationId, a.PositionId, a.GradeId, a.Title, a.ManagerEmploymentId, a.WorkSchedule, a.Fte, a.PayGroupId);

    private static Guid? EventIdOf(PeopleResult result)
    {
        if (result.Body is null)
        {
            return null;
        }

        var element = JsonSerializer.SerializeToElement(result.Body, JsonSerializerOptions.Web);
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty("eventId", out var id) && id.TryGetGuid(out var guid) ? guid : null;
    }

    /// <summary>The first possible day a refusal names (R-2632), or null.</summary>
    private static DateOnly? PossibleFromOf(PeopleResult result) => result.Extensions?.GetValueOrDefault(PayGroupMoveRules.PossibleFrom) as DateOnly?;

    private static string MessageOf(PeopleResult result) =>
        result.FieldErrors is { Count: > 0 } fields ? fields.Values.First()[0] : result.Error ?? "errors.data.rejected";

    private async Task FinishItemAsync(BulkUpdateItem item, string outcome, string? message, Guid? eventId, Guid? rollbackEventId, CancellationToken ct, DateOnly? possibleFrom = null)
    {
        PersonMerger.Touch(db, item, item.RowVersion, clock.UtcNow, actor.UserId);
        item.Status = outcome;
        item.Message = message;
        item.PossibleFrom = possibleFrom;
        item.EventId = eventId ?? item.EventId;
        item.RollbackEventId = rollbackEventId ?? item.RollbackEventId;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
    }

    private async Task SetStatusAsync(Guid id, string status, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var batch = await db.Set<BulkUpdate>().FirstAsync(b => b.Id == id, ct).ConfigureAwait(false);
        if (batch.Status == status)
        {
            return;
        }

        PersonMerger.Touch(db, batch, batch.RowVersion, clock.UtcNow, actor.UserId);
        batch.Status = status;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
    }

    private async Task MarkRollbackAsync(Guid id, string reasonCode, DateOnly effective, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var batch = await db.Set<BulkUpdate>().FirstAsync(b => b.Id == id, ct).ConfigureAwait(false);
        PersonMerger.Touch(db, batch, batch.RowVersion, clock.UtcNow, actor.UserId);
        batch.Status = BulkUpdateRules.StatusRollingBack;
        batch.RollbackReasonCode = reasonCode;
        batch.RollbackEffectiveDate = effective;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
    }

    /// <summary>The counts worked out again from the items, the status moved on when nothing remains, and the answer.</summary>
    private async Task<PeopleResult> ProgressAsync(Guid id, bool applying, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var counts = await db.Set<BulkUpdateItem>().AsNoTracking().Where(i => i.BulkUpdateId == id).GroupBy(i => i.Status).Select(g => new { Status = g.Key, N = g.Count() }).ToListAsync(ct).ConfigureAwait(false);
        int Of(string status) => counts.FirstOrDefault(c => c.Status == status)?.N ?? 0;
        var batch = await db.Set<BulkUpdate>().FirstAsync(b => b.Id == id, ct).ConfigureAwait(false);
        var now = clock.UtcNow;
        PersonMerger.Touch(db, batch, batch.RowVersion, now, actor.UserId);
        batch.PlannedCount = Of(BulkUpdateRules.Planned);
        batch.AppliedCount = Of(BulkUpdateRules.Applied);
        batch.FailedCount = Of(BulkUpdateRules.Failed);
        batch.UnchangedCount = Of(BulkUpdateRules.Unchanged);
        batch.RolledBackCount = Of(BulkUpdateRules.RolledBack);
        batch.ChangedSinceCount = Of(BulkUpdateRules.ChangedSince);
        var remaining = applying ? Of(BulkUpdateRules.Planned) : Of(BulkUpdateRules.Applied);
        if (remaining == 0)
        {
            batch.Status = applying ? BulkUpdateRules.StatusApplied : BulkUpdateRules.StatusRolledBack;
            if (applying)
            {
                batch.AppliedAt = now;
            }
            else
            {
                batch.RolledBackAt = now;
            }

            applier.RaiseFor(applying ? "hrm.bulk_update.applied" : "hrm.bulk_update.rolled_back", "hrm.bulk_update", batch.Id, now, actor.UserId,
                new { bulkUpdateId = batch.Id, companyId = batch.CompanyId, applied = batch.AppliedCount, failed = batch.FailedCount, rolledBack = batch.RolledBackCount, changedSince = batch.ChangedSinceCount });
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { id = batch.Id, status = batch.Status, remaining, applied = batch.AppliedCount, failed = batch.FailedCount, rolledBack = batch.RolledBackCount, changedSince = batch.ChangedSinceCount, rowVersion = batch.RowVersion });
    }

    private static object View(BulkUpdate b, IEnumerable<BulkUpdateItem> blocked) => new
    {
        id = b.Id,
        companyId = b.CompanyId,
        field = BulkUpdateRules.FieldOf(b.FieldCode)?.Name,
        value = b.ClearValue ? null : b.NewValue,
        clear = b.ClearValue,
        kind = b.Kind,
        reasonCode = b.ReasonCode,
        effectiveDate = b.EffectiveDate,
        status = b.Status,
        planned = b.PlannedCount,
        unchanged = b.UnchangedCount,
        blocked = b.BlockedCount,
        applied = b.AppliedCount,
        failed = b.FailedCount,
        rolledBack = b.RolledBackCount,
        changedSince = b.ChangedSinceCount,
        rowVersion = b.RowVersion,
        blockedItems = blocked.Select(i => new { employmentId = i.EmploymentId, message = i.Message, possibleFrom = i.PossibleFrom }).ToList(),
    };
}

/// <summary>The days payroll already covers, for many people at once (R-2632): the rule every single change has, asked before anybody approves.</summary>
internal static class BulkPaidDays
{
    /// <summary>The people whose new pay group cannot pay them from the date, with the first day it can. The days a later event keeps for another group are not the batch's.</summary>
    public static async Task<Dictionary<Guid, DateOnly>> PaidElsewhereAsync(HrmDbContext db, IReadOnlyDictionary<Guid, Guid> groups, DateOnly date, string kind, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(groups);
        var paid = (await PaidMonths.ReadAsync(db, [.. groups.Keys], date, ct).ConfigureAwait(false)).Where(p => p.Group != groups[p.EmploymentId]).ToLookup(p => p.EmploymentId);
        var people = paid.Select(p => p.Key).ToList();
        if (people.Count == 0)
        {
            return [];
        }

        var stored = (await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => people.Contains(a.EmploymentId)).ToListAsync(ct).ConfigureAwait(false)).ToLookup(a => a.EmploymentId);
        var events = (await db.Set<EmploymentEvent>().AsNoTracking().Where(e => people.Contains(e.EmploymentId)).OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).ToListAsync(ct).ConfigureAwait(false)).ToLookup(e => e.EmploymentId);
        var result = new Dictionary<Guid, DateOnly>();
        foreach (var person in people)
        {
            var change = new TimelineEvent(Guid.CreateVersion7(now), kind, date, "approved", null, new System.Text.Json.Nodes.JsonObject { [AssignmentKeys.PayGroup] = groups[person].ToString("D") });
            var planned = EmploymentTimeline.Plan([.. events[person].Select(EmploymentApplier.ToTimeline), change], out _);
            if (PayGroupMoveRules.FirstPossible(PaidMonths.Spans([.. stored[person]]), PaidMonths.Spans(planned), [.. paid[person]]) is { } day)
            {
                result[person] = day;
            }
        }

        return result;
    }

    /// <summary>
    /// The first day on which everybody a way back would change can go back to the pay group they had, or null when the day asked for is possible (R-2635). Whoever had none can always go back, and whoever was
    /// changed again since is left alone, so neither counts.
    /// </summary>
    public static async Task<DateOnly?> BackPossibleFromAsync(HrmDbContext db, BulkUpdate batch, DateOnly effective, DateOnly today, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.FieldCode != BulkUpdateRules.PayGroupCode)
        {
            return null;
        }

        var items = await db.Set<BulkUpdateItem>().AsNoTracking().Where(i => i.BulkUpdateId == batch.Id && i.Status == BulkUpdateRules.Applied)
            .Select(i => new { i.EmploymentId, i.NewValue, i.ReplacedAt, i.ReplacedValue, i.OldValue }).ToListAsync(ct).ConfigureAwait(false);
        var back = items.Select(i => (i.EmploymentId, i.NewValue, Before: BulkUpdateRules.RestoreValue(i.ReplacedAt, i.ReplacedValue, i.OldValue))).Where(i => Guid.TryParse(i.Before, out _)).ToList();
        var ids = back.Select(i => i.EmploymentId).ToList();
        DateOnly[] days = [effective, effective > today ? effective : today];
        var rows = (await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => ids.Contains(a.EmploymentId)).Select(a => new { a.EmploymentId, a.ValidFrom, a.ValidTo, a.PayGroupId }).ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(a => a.EmploymentId);
        var groups = back.Where(i => days.All(day => BulkUpdateRules.Same(rows[i.EmploymentId].FirstOrDefault(a => a.ValidFrom <= day && (a.ValidTo is null || a.ValidTo > day))?.PayGroupId?.ToString("D"), i.NewValue)))
            .ToDictionary(i => i.EmploymentId, i => Guid.Parse(i.Before!));
        var refused = await PaidElsewhereAsync(db, groups, effective, batch.Kind, now, ct).ConfigureAwait(false);
        return refused.Count == 0 ? null : refused.Values.Max();
    }
}

/// <summary>
/// The end of an approval of a bulk update's rollback (document type <c>hrm.bulk_update_rollback</c>; review S1.73a M2, R-1351), on the deciding transaction: approved lets the
/// rollback run; rejected, returned or cancelled leaves the batch applied as it was (a rollback may be asked for again).
/// </summary>
internal sealed class BulkUpdateRollbackHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : IWorkflowOutcomeHandler
{
    public string DocumentType => BulkUpdateRules.RollbackDocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = new HrmDbContext(Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<DbContextOptions<HrmDbContext>>(services));
        db.Database.SetDbConnection(transaction.Connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
        var row = await db.Set<BulkUpdate>().FirstOrDefaultAsync(x => x.Id == outcome.DocumentId && x.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.hrm.bulk.not_found");
        if (!ReturnedRequests.GoesOn(outcome, row.Status == BulkUpdateRules.StatusRollbackPending && row.RollbackInstanceId == outcome.InstanceId, false, "errors.hrm.bulk.not_pending"))
        {
            return;
        }

        // Payroll may have covered the day since it was asked for: asked again on the deciding day (R-2635, as R-2632 for one person).
        if (outcome.Outcome == WorkflowOutcomes.Approved && row.RollbackEffectiveDate is { } effective)
        {
            var today = await Microsoft.Extensions.DependencyInjection.ActivatorUtilities.CreateInstance<EmploymentApplier>(services, db).TodayAsync(row.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
            if (await BulkPaidDays.BackPossibleFromAsync(db, row, effective, today, clock.UtcNow, cancellationToken).ConfigureAwait(false) is not null)
            {
                throw new WorkflowException(PayGroupMoveRules.PaidElsewhere);
            }
        }

        PersonMerger.Touch(db, row, row.RowVersion, clock.UtcNow, actor.UserId);
        row.Status = outcome.Outcome == WorkflowOutcomes.Approved ? BulkUpdateRules.StatusRollbackApproved : BulkUpdateRules.StatusApplied;
        if (row.Status == BulkUpdateRules.StatusApplied)
        {
            row.RollbackReasonCode = null;
            row.RollbackEffectiveDate = null;
            row.RollbackInstanceId = null;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The end of an approval of a bulk update (document type <c>hrm.bulk_update</c>), on the deciding transaction: approved lets the batch be applied; rejected, returned or
/// cancelled ends it (a new batch is made to try again).
/// </summary>
internal sealed class BulkUpdateHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : IWorkflowOutcomeHandler
{
    public string DocumentType => BulkUpdateRules.DocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = new HrmDbContext(Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<DbContextOptions<HrmDbContext>>(services));
        db.Database.SetDbConnection(transaction.Connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
        var row = await db.Set<BulkUpdate>().FirstOrDefaultAsync(x => x.Id == outcome.DocumentId && x.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.hrm.bulk.not_found");
        if (!ReturnedRequests.GoesOn(outcome, row.Status == BulkUpdateRules.StatusPending, false, "errors.hrm.bulk.not_pending"))
        {
            return;
        }

        PersonMerger.Touch(db, row, row.RowVersion, clock.UtcNow, actor.UserId);
        row.Status = outcome.Outcome switch
        {
            WorkflowOutcomes.Approved => BulkUpdateRules.StatusApproved,
            WorkflowOutcomes.Rejected => BulkUpdateRules.StatusRejected,
            _ => BulkUpdateRules.StatusCancelled,
        };
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
