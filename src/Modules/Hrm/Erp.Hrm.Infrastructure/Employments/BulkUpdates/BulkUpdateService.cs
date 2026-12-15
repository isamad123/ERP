using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Employments;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Employments;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Employments.BulkUpdates;

/// <summary>
/// Bulk update of one assignment or job field across a selected set of employees (slice S1.73a instalment 2; FR-HRM-EMP-12, R-955, FR-XM-28, FR-XM-32): the batch is previewed as it
/// is made, held for a second person under document type <c>hrm.bulk_update</c>, applied in chunks and rolled back by corrective events. Every change is an employment event
/// written by the employment service for the person (so the permission, the data scope, the impact check, the strength rule and every other rule of a single change hold for each),
/// never a direct edit. An event kind that needs its own approval per person is refused here, so a bulk update never bypasses it. At most 5,000 people.
/// </summary>
internal sealed class BulkUpdateService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ISettings settings,
    IWorkflowService workflow,
    IEmploymentService employments,
    EmploymentApplier applier) : IBulkUpdateService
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
        else if (!EmploymentCatalogue.Default.IsReason(request.Kind!, request.ReasonCode))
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
        var date = request.EffectiveDate!.Value;
        var kind = request.Kind!;

        // An event kind that needs its own approval for each person is not for a bulk update (FR-XM-32: a bulk update never bypasses it).
        if (await KindNeedsEventApprovalAsync(company, kind, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["kind"] = [BulkUpdateRules.KindNeedsEventApproval] });
        }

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

        var items = new List<BulkUpdateItem>(found.Count);
        foreach (var (employment, assignment) in found)
        {
            var oldValue = assignment is null ? null : BulkUpdateRules.ValueOf(field, assignment);
            var (outcome, message) = BulkUpdateRules.Classify(CurrentStatuses.Contains(employment.Status), employment.JoiningDate, date, assignment is not null, oldValue, clear ? null : value);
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
        if (batch is null || !await scope.AllowsAsync(batch, BulkUpdateAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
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
            // Everybody the batch changes is a subject of the approval: none of them can approve a batch that changes them (FR-XM-32).
            var subjects = await (from i in db.Set<BulkUpdateItem>().AsNoTracking()
                                  join e in db.Set<Employment>().AsNoTracking() on i.EmploymentId equals e.Id
                                  where i.BulkUpdateId == batch.Id && i.Status == BulkUpdateRules.Planned && e.UserRef != null
                                  select e.UserRef!.Value).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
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
        if (batch is null || !await scope.AllowsAsync(batch, BulkUpdateAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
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
        if (batch is null || !await scope.AllowsAsync(batch, BulkUpdateAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (batch.Status is not (BulkUpdateRules.StatusApproved or BulkUpdateRules.StatusApplying))
        {
            return PeopleResult.Conflict(BulkUpdateRules.NotApproved);
        }

        // The setting may have changed since the preview: a kind that needs approval per person is never applied in bulk.
        if (await KindNeedsEventApprovalAsync(batch.CompanyId, batch.Kind, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(BulkUpdateRules.KindNeedsEventApproval);
        }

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

            var change = new EmploymentChangeRequest
            {
                Kind = batch.Kind,
                ReasonCode = batch.ReasonCode,
                EffectiveDate = batch.EffectiveDate,
                Notes = marker,
                Assignment = BulkUpdateRules.Assignment(field, batch.NewValue, batch.ClearValue),
                RowVersion = employment.RowVersion,
            };
            var result = await employments.RecordChangeAsync(item.EmploymentId, change, cancellationToken).ConfigureAwait(false);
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
                await FinishItemAsync(item, BulkUpdateRules.Failed, MessageOf(result), null, null, cancellationToken).ConfigureAwait(false);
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
        if (batch is null || !await scope.AllowsAsync(batch, BulkUpdateAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (batch.Status is not (BulkUpdateRules.StatusApplied or BulkUpdateRules.StatusRollingBack))
        {
            return PeopleResult.Conflict(BulkUpdateRules.NotApplied);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var reasonCode = request.ReasonCode ?? batch.RollbackReasonCode;
        if (reasonCode is null || !EmploymentCatalogue.Default.IsReason(batch.Kind, reasonCode))
        {
            errors["reasonCode"] = [reasonCode is null ? PersonService.Required : PersonService.UnknownCode];
        }

        var today = await applier.TodayAsync(batch.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var effective = request.EffectiveDate ?? batch.RollbackEffectiveDate ?? today;
        if (effective < batch.EffectiveDate)
        {
            errors["effectiveDate"] = [BulkUpdateRules.RollbackBeforeEffective];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var field = BulkUpdateRules.FieldOf(batch.FieldCode)!;
        var chunk = Math.Clamp(request.Limit ?? DefaultChunk, 1, MaxChunk);
        await MarkRollbackAsync(id, reasonCode!, effective, cancellationToken).ConfigureAwait(false);

        var itemIds = await db.Set<BulkUpdateItem>().AsNoTracking().Where(i => i.BulkUpdateId == id && i.Status == BulkUpdateRules.Applied).OrderBy(i => i.Id).Select(i => i.Id).Take(chunk).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var itemId in itemIds)
        {
            db.ChangeTracker.Clear();
            var item = await db.Set<BulkUpdateItem>().FirstAsync(i => i.Id == itemId, cancellationToken).ConfigureAwait(false);

            // A person whose field was changed again since is left alone and listed: the value now is not the one this batch wrote.
            var current = await AssignmentOnAsync(item.EmploymentId, effective > today ? effective : today, cancellationToken).ConfigureAwait(false);
            if (current is null || !BulkUpdateRules.Same(BulkUpdateRules.ValueOf(field, current), item.NewValue))
            {
                await FinishItemAsync(item, BulkUpdateRules.ChangedSince, BulkUpdateRules.ChangedSinceMessage, null, null, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (BulkUpdateRules.Restore(field, item.OldValue) is not { } restore)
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

            var result = await employments.RecordChangeAsync(item.EmploymentId, new EmploymentChangeRequest
            {
                Kind = batch.Kind,
                ReasonCode = reasonCode,
                EffectiveDate = effective,
                Notes = Marker(id, rollback: true),
                Assignment = restore,
                RowVersion = employment.RowVersion,
            }, cancellationToken).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            item = await db.Set<BulkUpdateItem>().FirstAsync(i => i.Id == itemId, cancellationToken).ConfigureAwait(false);
            if (result.Outcome is PeopleOutcome.Created or PeopleOutcome.Done)
            {
                await FinishItemAsync(item, BulkUpdateRules.RolledBack, null, null, EventIdOf(result), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await FinishItemAsync(item, BulkUpdateRules.RollbackFailed, result.Outcome == PeopleOutcome.Pending ? BulkUpdateRules.ItemWaitingApproval : MessageOf(result), EventIdOf(result), null, cancellationToken).ConfigureAwait(false);
            }
        }

        return await ProgressAsync(id, applying: false, cancellationToken).ConfigureAwait(false);
    }

    // ================================================================== helpers

    private static string Marker(Guid id, bool rollback = false) => (rollback ? "bulk-rollback:" : "bulk:") + id.ToString("N");

    private async Task<bool> KindNeedsEventApprovalAsync(Guid company, string kind, CancellationToken ct)
    {
        var value = (await settings.GetAsync(EmploymentService.ApprovalKindsSetting, new SettingContext(company, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.Array && value.EnumerateArray().Any(k => k.ValueKind == JsonValueKind.String && k.GetString() == kind);
    }

    /// <summary>The people of the selection with their assignment in force on the date: a list (those the caller may read) or a filter over the company's current employees.</summary>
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
            query = query.Where(e => CurrentStatuses.Contains(e.Status));
        }

        query = await scope.ApplyAsync(query, EmploymentAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var people = await query.OrderBy(e => e.EmployeeNo).Take(BulkUpdateRules.MaxRows + 1).ToListAsync(ct).ConfigureAwait(false);
        var ids2 = people.Select(e => e.Id).ToList();
        var rows = await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => ids2.Contains(a.EmploymentId) && a.ValidFrom <= date && (a.ValidTo == null || a.ValidTo > date)).ToListAsync(ct).ConfigureAwait(false);
        var byEmployment = rows.GroupBy(a => a.EmploymentId).ToDictionary(g => g.Key, g => ToValues(g.OrderByDescending(a => a.ValidFrom).First()));
        var result = new List<(Employment, AssignmentValues?)>(people.Count);
        foreach (var e in people)
        {
            var values = byEmployment.GetValueOrDefault(e.Id);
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

    private static AssignmentValues ToValues(EmploymentAssignment a) => new(a.OrgUnitId, a.BranchId, a.LocationId, a.PositionId, a.GradeId, a.Title, a.ManagerEmploymentId, a.WorkSchedule, a.Fte);

    private static Guid? EventIdOf(PeopleResult result)
    {
        if (result.Body is null)
        {
            return null;
        }

        var element = JsonSerializer.SerializeToElement(result.Body, JsonSerializerOptions.Web);
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty("eventId", out var id) && id.TryGetGuid(out var guid) ? guid : null;
    }

    private static string MessageOf(PeopleResult result) =>
        result.FieldErrors is { Count: > 0 } fields ? fields.Values.First()[0] : result.Error ?? "errors.data.rejected";

    private async Task FinishItemAsync(BulkUpdateItem item, string outcome, string? message, Guid? eventId, Guid? rollbackEventId, CancellationToken ct)
    {
        PersonMerger.Touch(db, item, item.RowVersion, clock.UtcNow, actor.UserId);
        item.Status = outcome;
        item.Message = message;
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
        blockedItems = blocked.Select(i => new { employmentId = i.EmploymentId, message = i.Message }).ToList(),
    };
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
        if (row.Status != BulkUpdateRules.StatusPending)
        {
            throw new WorkflowException("errors.hrm.bulk.not_pending");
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
