using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Tasks;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Geo;
using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Contracts.Numbering;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Tasks;

/// <summary>Drafts (slice S1.67a Build item 2; FR-HRM-TFA-01, -03 to -06, -40, -65): made from a type and optionally a template, numbered when made, changed while a draft.</summary>
internal sealed partial class TaskService
{
    public const string TypeUnknown = "errors.hrm.task.type_unknown";
    public const string TemplateUnknown = "errors.hrm.task.template_unknown";
    public const string TitleRequired = "errors.hrm.task.title_required";
    public const string NotDraft = "errors.hrm.task.not_draft";
    public const string PlaceInvalid = "errors.hrm.task.assigned_location_invalid";
    public const string DependencyInvalid = "errors.hrm.task.dependency_invalid";
    public const string DatesInvalid = "errors.hrm.task.dates_invalid";
    public const string ReviewerRequired = "errors.hrm.task.reviewer_required";
    public const string ActivityInvalid = "errors.hrm.task.activity_invalid";
    public const string StepMissing = "errors.hrm.task.compulsory_step_missing";

    private const int MaxDependencies = 20;

    public async Task<PeopleResult> CreateAsync(TaskWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(TaskPermissions.Create, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (write.CompanyId is not { } company)
        {
            return PeopleResult.Fields(Error("companyId", "errors.data.required"));
        }

        if (!await callerAccess.CoversCompanyAsync(TaskPermissions.Create, company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var plan = await PlanAsync(company, write, null, cancellationToken).ConfigureAwait(false);
        if (plan.Refusal is not null)
        {
            return plan.Refusal;
        }

        PeopleResult? answer = null;
        await using var custom = await CustomAsync(company, null, write.Custom, null, false, cancellationToken).ConfigureAwait(false);
        if (custom.Refusal is not null)
        {
            return custom.Refusal;
        }

        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await HrmTransactions.BeginAsync(db, cancellationToken).ConfigureAwait(false); // a savepoint inside the import engine's transaction (S1.67b, TFA-12)
            var now = clock.UtcNow;
            var today = await TodayAsync(company, now, cancellationToken).ConfigureAwait(false);
            var newId = Guid.CreateVersion7(now);
            var task = new WorkTask
            {
                Id = newId,
                CompanyId = company,
                TaskNo = HrmImportMode.DryRun ? HrmImportMode.Placeholder(newId) // a check run takes no number from the series
                    : await numbers.AssignAsync(new NumberRequest(TaskNames.NumberType, company, null, today), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false),
                Status = TaskStatuses.Draft,
                Custom = custom.Check is { } c ? JsonDocument.Parse(c.Values.RootElement.GetRawText()) : JsonDocument.Parse("{}"),
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
            };
            await FillAsync(task, plan, cancellationToken).ConfigureAwait(false);
            db.Add(task);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            AddCheckpoints(task, plan.Checkpoints, now);
            TaskHistory.Add(db, task, "created", actor.UserId, now, now, now, to: TaskStatuses.Draft, details: new { type = plan.Type.Code, template = plan.Template?.Code });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            answer = new PeopleResult(PeopleOutcome.Created, Body: await BodyAsync(task, cancellationToken).ConfigureAwait(false));
        }).ConfigureAwait(false);
        return answer!;
    }

    public async Task<PeopleResult> UpdateDraftAsync(Guid id, TaskWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var stored = await db.Set<WorkTask>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
        if (stored is null || !await CanReadAsync(stored, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (stored.CreatedBy != actor.UserId && !(await permissions.HasPermissionAsync(TaskPermissions.Create, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(stored, Erp.Hrm.Application.Generated.WorkTaskAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false)))
        {
            return PeopleResult.Forbidden();
        }

        if (stored.Status != TaskStatuses.Draft)
        {
            return PeopleResult.Conflict(NotDraft);
        }

        var plan = await PlanAsync(stored.CompanyId, write with { CompanyId = stored.CompanyId }, stored, cancellationToken).ConfigureAwait(false);
        if (plan.Refusal is not null)
        {
            return plan.Refusal;
        }

        await using var custom = await CustomAsync(stored.CompanyId, stored.Id, write.Custom, stored.Custom, true, cancellationToken).ConfigureAwait(false);
        if (custom.Refusal is not null)
        {
            return custom.Refusal;
        }

        PeopleResult? answer = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var task = await LockAsync(id, cancellationToken).ConfigureAwait(false);
            if (task is null || task.Status != TaskStatuses.Draft || (write.RowVersion is { } v && v != task.RowVersion))
            {
                answer = PeopleResult.Conflict(task is null || task.Status != TaskStatuses.Draft ? NotDraft : Stale);
                return;
            }

            var now = clock.UtcNow;
            await FillAsync(task, plan, cancellationToken).ConfigureAwait(false);
            if (custom.Check is { } c)
            {
                task.Custom = JsonDocument.Parse(c.Values.RootElement.GetRawText());
            }

            EmploymentApplier.Bump(task, now, actor.UserId);
            await db.Set<TaskCheckpoint>().Where(x => x.TaskId == task.Id).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false); // a draft's checkpoints are replaced as a set
            AddCheckpoints(task, plan.Checkpoints, now);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            answer = new PeopleResult(PeopleOutcome.Done, Body: await BodyAsync(task, cancellationToken).ConfigureAwait(false));
        }).ConfigureAwait(false);
        return answer!;
    }

    /// <summary>What a draft write resolves to: the type and template versions in force and the task's own values over theirs.</summary>
    private sealed record DraftPlan(
        PeopleResult? Refusal,
        TaskType Type,
        TaskTemplate? Template,
        TaskWrite Write,
        TaskLocationPolicy Location,
        TaskEvidenceRules Evidence,
        IReadOnlyList<TaskCheckpointDefinition> Checkpoints,
        bool Ordered,
        string Priority,
        string ReviewerRule,
        string Mode,
        GeoPoint? Point,
        IReadOnlyList<Guid> DependsOn,
        Guid? TemplateId = null)
    {
        public static DraftPlan Refused(PeopleResult refusal) => new(refusal, null!, null, null!, TaskLocationPolicy.None, TaskEvidenceRules.None, [], false, "normal", "line_manager", "each", null, []);
    }

    private async Task<DraftPlan> PlanAsync(Guid company, TaskWrite w, WorkTask? stored, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        TaskTemplate? template = null;
        if (w.TemplateCode is { } templateCode)
        {
            template = await db.Set<TaskTemplate>().AsNoTracking().FirstOrDefaultAsync(t => t.CompanyId == company && t.Code == templateCode && t.Status == "active", ct).ConfigureAwait(false);
            if (template is null)
            {
                errors["templateCode"] = [TemplateUnknown];
            }
        }

        var typeCode = w.TypeCode ?? template?.TypeCode;
        var type = typeCode is null ? null : await db.Set<TaskType>().AsNoTracking().FirstOrDefaultAsync(t => t.CompanyId == company && t.Code == typeCode && t.Status == "active", ct).ConfigureAwait(false);
        if (type is null)
        {
            errors["typeCode"] = [TypeUnknown];
            return DraftPlan.Refused(PeopleResult.Fields(errors));
        }

        var title = (w.Title ?? template?.Title)?.Trim();
        if (string.IsNullOrEmpty(title) || title.Length > TaskRules.MaxTitle)
        {
            errors["title"] = [TitleRequired];
        }

        var priority = w.Priority ?? template?.Priority ?? "normal";
        if (!TaskSetupService.Priorities.Contains(priority))
        {
            errors["priority"] = [TaskSetupService.PriorityInvalid];
        }

        var mode = w.CompletionMode ?? type.CompletionMode;
        if (!TaskSetupService.Modes.Contains(mode))
        {
            errors["completionMode"] = [TaskSetupService.ModeInvalid];
        }

        var reviewerRule = w.ReviewerRule ?? (w.ReviewerEmploymentId is not null ? "named" : null) ?? template?.ReviewerRule ?? type.ReviewerRule;
        if (!TaskSetupService.ReviewerRules.Contains(reviewerRule))
        {
            errors["reviewerRule"] = [TaskSetupService.ReviewerRuleInvalid];
        }

        var (location, locationProblems) = w.LocationPolicy is { ValueKind: not JsonValueKind.Null } ? TaskLocationPolicy.Parse(w.LocationPolicy) : TaskLocationPolicy.Parse(type.LocationPolicy.RootElement);
        if (locationProblems.Count > 0)
        {
            errors["locationPolicy"] = [TaskRules.LocationPolicyInvalid];
        }

        // A draft changed without naming a template again keeps the template it was made from and the evidence rules fixed then (G11; a change of type starts again from the type).
        var keptTemplate = template is null && stored?.TemplateId is not null && stored.TypeId == type.Id;
        var evidence = TaskEvidenceRules.Parse((keptTemplate ? stored!.EvidenceRules : template?.EvidenceRules ?? type.EvidenceRules).RootElement).Rules;
        var checkpointSource = w.Checkpoints is { ValueKind: not JsonValueKind.Null } ? w.Checkpoints : (template?.Checkpoints ?? type.Checkpoints).RootElement;
        var (checkpoints, checkpointsValid) = TaskRules.ParseCheckpoints(checkpointSource);
        if (!checkpointsValid)
        {
            errors["checkpoints"] = [TaskRules.CheckpointsInvalid];
        }

        // FR-HRM-TFA-07, R-3730: the compulsory steps of the kind. A write with its own steps that lacks one is refused by name; a write without steps (a template, an import,
        // a repeating rule) gets the missing ones added.
        var missing = TaskRules.MissingCompulsory(TaskRules.ParseCheckpoints(type.Checkpoints.RootElement).Checkpoints, checkpoints);
        if (checkpointsValid && missing.Count > 0)
        {
            if (w.Checkpoints is { ValueKind: not JsonValueKind.Null })
            {
                return DraftPlan.Refused(PeopleResult.Fields(new Dictionary<string, string[]> { ["checkpoints"] = [StepMissing] })
                    with { Extensions = new Dictionary<string, object?> { ["missingSteps"] = missing.Select(m => m.Title).ToArray() } });
            }

            checkpoints = [.. checkpoints.Where(c => !missing.Any(m => TaskRules.SameStep(m, c))), .. missing];
        }

        if (w.ExpectedMinutes is { } minutes && minutes is < 1 or > 100_000)
        {
            errors["expectedMinutes"] = [TaskSetupService.MinutesInvalid];
        }

        if (w.StartDate is { } start && w.DueAt is { } due && DateOnly.FromDateTime(due.UtcDateTime) < start.AddDays(-1))
        {
            errors["dueAt"] = [DatesInvalid];
        }

        foreach (var (field, text, max) in new[] { ("description", w.Description, 20_000), ("instructions", w.Instructions, 20_000), ("deliverables", w.Deliverables, 20_000) })
        {
            if (text is { } t && t.Length > max)
            {
                errors[field] = [TaskStateMachine.TextTooLong];
            }
        }

        GeoPoint? point = null;
        if (w.AssignedLocation is { } place)
        {
            if (place.SiteId is { } site)
            {
                if (place.Latitude is not null || place.Longitude is not null || place.RadiusM is not null
                    || !await db.Set<AttendanceSite>().AnyAsync(s => s.Id == site && s.CompanyId == company && s.Status != "archived", ct).ConfigureAwait(false))
                {
                    errors["assignedLocation"] = [PlaceInvalid];
                }
            }
            else if (place.Latitude is not { } lat || place.Longitude is not { } lon || lat is < -90m or > 90m || lon is < -180m or > 180m || place.RadiusM is not { } r || r is <= 0m or > 100_000m)
            {
                errors["assignedLocation"] = [PlaceInvalid];
            }
            else
            {
                point = new GeoPoint(lat, lon);
            }
        }

        if (location.RequiresAssignedLocation && w.AssignedLocation is null)
        {
            errors["assignedLocation"] = [PlaceInvalid];
        }

        var depends = (w.DependsOn ?? []).Distinct().ToList();
        if (depends.Count > MaxDependencies || (stored is not null && depends.Contains(stored.Id))
            || (depends.Count > 0 && await db.Set<WorkTask>().CountAsync(t => depends.Contains(t.Id) && t.CompanyId == company, ct).ConfigureAwait(false) != depends.Count))
        {
            errors["dependsOn"] = [DependencyInvalid];
        }

        if (w.ReviewerEmploymentId is { } reviewer && !await db.Set<Employment>().AnyAsync(e => e.Id == reviewer && e.CompanyId == company && CurrentEmployment.Contains(e.Status), ct).ConfigureAwait(false))
        {
            errors["reviewerEmploymentId"] = [ReviewerRequired];
        }

        if (w.OrgUnitId is { } unit && !await db.Database.SqlQuery<bool>($"select exists (select 1 from org.org_units u where u.id = {unit} and u.company_id = {company}) as \"Value\"").SingleAsync(ct).ConfigureAwait(false))
        {
            errors["orgUnitId"] = ["errors.data.not_found"];
        }

        if (w.LocationId is { } loc && !await db.Database.SqlQuery<bool>($"select exists (select 1 from org.locations l where l.id = {loc} and l.company_id = {company}) as \"Value\"").SingleAsync(ct).ConfigureAwait(false))
        {
            errors["locationId"] = ["errors.data.not_found"];
        }

        if (w.ActivityCode is { } activity && activity != stored?.ActivityCode
            && !(await optionLists.ItemsAsync(TaskNames.ActivityList, true, ct).ConfigureAwait(false)).Any(i => i.Code == activity))
        {
            errors["activityCode"] = [ActivityInvalid];
        }

        return errors.Count > 0
            ? DraftPlan.Refused(PeopleResult.Fields(errors))
            : new DraftPlan(null, type, template, w, location, evidence, checkpoints, w.CheckpointsOrdered ?? type.CheckpointsOrdered, priority, reviewerRule, mode, point, depends,
                template?.Id ?? (keptTemplate ? stored!.TemplateId : null));
    }

    private async Task FillAsync(WorkTask task, DraftPlan plan, CancellationToken ct)
    {
        var w = plan.Write;
        task.TypeId = plan.Type.Id;
        task.TemplateId = plan.TemplateId;
        task.ActivityCode = w.ActivityCode;
        task.Title = (w.Title ?? plan.Template?.Title)!.Trim();
        task.Description = Clean(w.Description);
        task.Instructions = Clean(w.Instructions ?? plan.Template?.Instructions);
        task.Deliverables = Clean(w.Deliverables ?? plan.Template?.Deliverables);
        task.Priority = plan.Priority;
        task.StartDate = w.StartDate;
        task.DueAt = w.DueAt;
        task.ExpectedMinutes = w.ExpectedMinutes ?? plan.Template?.ExpectedMinutes;
        task.OrgUnitId = w.OrgUnitId;
        task.LocationId = w.LocationId;
        task.ProjectRef = w.ProjectRef;
        task.ReviewerRule = plan.ReviewerRule;
        task.ReviewerEmploymentId = w.ReviewerEmploymentId;
        task.CompletionMode = plan.Mode;
        task.LocationPolicy = JsonDocument.Parse(plan.Location.ToJson().ToJsonString());
        task.EvidenceRules = JsonDocument.Parse(plan.Evidence.ToJson().ToJsonString());
        task.CheckpointsOrdered = plan.Ordered;
        task.AssignedSiteId = w.AssignedLocation?.SiteId;
        if (plan.Point is { } point)
        {
            var enc = await keys.GetAsync(ct).ConfigureAwait(false);
            task.AssignedPoint = TaskPlaceCodec.Seal(point, enc, TaskNames.AssignedPointPurpose);
            task.AssignedRadiusM = Math.Round(w.AssignedLocation!.RadiusM!.Value, 2);
        }
        else
        {
            task.AssignedPoint = null;
            task.AssignedRadiusM = null;
        }

        task.DependsOn = Doc(plan.DependsOn);
        task.BlockStart = w.BlockStart == true && plan.DependsOn.Count > 0;
    }

    private void AddCheckpoints(WorkTask task, IReadOnlyList<TaskCheckpointDefinition> checkpoints, DateTimeOffset now)
    {
        var order = 1;
        foreach (var c in checkpoints)
        {
            db.Add(new TaskCheckpoint
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = task.CompanyId,
                TaskId = task.Id,
                SortOrder = order++,
                Title = c.Title,
                Required = c.Required,
                EvidenceKinds = Doc(c.EvidenceKinds),
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
            });
        }
    }

    /// <summary>The custom values of a write checked (FR-HRM-TFA-65; S1.15b): the refusal, or the check to dispose after the save.</summary>
    private async Task<CustomOutcome> CustomAsync(Guid company, Guid? rowId, JsonElement? requested, JsonDocument? stored, bool update, CancellationToken ct)
    {
        var access = await fields.ForAsync(Erp.Hrm.Application.Generated.WorkTaskAccess.Fields, update ? "update" : "create", company, ct).ConfigureAwait(false);
        var denied = new List<string>();
        var merged = FieldShaping.MergeCustom(requested, stored, access, denied);
        if (denied.Count > 0)
        {
            return new(null, new PeopleResult(PeopleOutcome.Invalid, FieldShaping.NotEditable,
                FieldErrors: denied.Distinct(StringComparer.Ordinal).ToDictionary(f => f, _ => new[] { FieldShaping.NotEditable }, StringComparer.Ordinal)));
        }

        var check = await customFields.CheckAsync(new CustomWrite("hrm.tasks", rowId, company, merged, stored, key => access.CanEdit(FieldAccessMap.CustomPrefix + key), update) { Sent = requested is not null }, ct).ConfigureAwait(false);
        if (check.Errors.Count > 0)
        {
            var refusal = PeopleResult.Fields(check.Errors.ToDictionary(e => e.Key, e => new[] { e.Value }, StringComparer.Ordinal));
            await check.DisposeAsync().ConfigureAwait(false);
            return new(null, refusal);
        }

        return new(check, null);
    }

    private sealed class CustomOutcome(CustomCheck? check, PeopleResult? refusal) : IAsyncDisposable
    {
        public CustomCheck? Check { get; } = check;

        public PeopleResult? Refusal { get; } = refusal;

        public ValueTask DisposeAsync() => Check?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private Task<DateOnly> TodayAsync(Guid company, DateTimeOffset now, CancellationToken ct) => applier.TodayAsync(company, now, ct);
}
