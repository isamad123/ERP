using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Tasks;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Tasks;

/// <summary>
/// Task types and templates (slice S1.67a Build item 1; FR-HRM-TFA-05, -07, -08, -37, -41, -63, -65, -66; R-1002). A type or template is versioned: a change is a new
/// version and the one before is superseded, so a task keeps exactly the rules it was made with. Writes need <c>hrm.task_types.manage</c> or
/// <c>hrm.task_templates.manage</c> within the company's scope; reads need any task permission (configuration, no personal data). The package export and import move
/// a company's active types and templates as JSON (format <c>erp.task-setup/1</c>); an import makes new versions and never deletes.
/// </summary>
internal sealed class TaskSetupService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ICallerAccess caller) : ITaskSetupService
{
    public const string CodeTaken = "errors.hrm.task_setup.code_taken";
    public const string NotActive = "errors.hrm.task_setup.not_active";
    public const string NameRequired = "errors.hrm.task_setup.name_required";
    public const string CodeInvalid = "errors.hrm.task_setup.code_invalid";
    public const string ModeInvalid = "errors.hrm.task_setup.completion_mode_invalid";
    public const string ReviewerRuleInvalid = "errors.hrm.task_setup.reviewer_rule_invalid";
    public const string RetentionInvalid = "errors.hrm.task_setup.retention_invalid";
    public const string TypeUnknown = "errors.hrm.task_setup.type_unknown";
    public const string TitleRequired = "errors.hrm.task_setup.title_required";
    public const string PriorityInvalid = "errors.hrm.task_setup.priority_invalid";
    public const string MinutesInvalid = "errors.hrm.task_setup.expected_minutes_invalid";
    public const string PackageInvalid = "errors.hrm.task_setup.package_invalid";
    public const string Stale = "errors.data.concurrency";
    public const string PackageFormat = "erp.task-setup/1";

    public static IReadOnlyList<string> Priorities { get; } = ["low", "normal", "high", "urgent"];

    public static IReadOnlyList<string> Modes { get; } = ["each", "shared"];

    public static IReadOnlyList<string> ReviewerRules { get; } = ["named", "line_manager", "assigner"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> TypesAsync(Guid? companyId, bool includeRetired, CancellationToken cancellationToken)
    {
        if (!await MayReadAsync(null, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (companyId is not { } company)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = ["errors.data.required"] });
        }

        if (!await MayReadAsync(company, cancellationToken).ConfigureAwait(false))
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { items = Array.Empty<object>() });
        }

        var rows = await db.Set<TaskType>().AsNoTracking().Where(t => t.CompanyId == company && (t.Status == "active" || (includeRetired && t.Status == "retired")))
            .OrderBy(t => t.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = rows.Select(TypeBody) });
    }

    public async Task<PeopleResult> TypeAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await MayReadAsync(null, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<TaskType>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await MayReadAsync(row.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var versions = await db.Set<TaskType>().AsNoTracking().Where(t => t.CompanyId == row.CompanyId && t.Code == row.Code).OrderByDescending(t => t.VersionNo)
            .Select(t => new { t.Id, t.VersionNo, t.Status, t.CreatedAt }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { type = TypeBody(row), versions });
    }

    public Task<PeopleResult> CreateTypeAsync(TaskTypeWrite write, CancellationToken cancellationToken) => SaveTypeAsync(null, write, cancellationToken);

    public Task<PeopleResult> NewTypeVersionAsync(Guid id, TaskTypeWrite write, CancellationToken cancellationToken) => SaveTypeAsync(id, write, cancellationToken);

    public async Task<PeopleResult> RetireTypeAsync(Guid id, TaskSetupRetire retire, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(retire);
        var row = await db.Set<TaskType>().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await MayManageAsync(TaskPermissions.TypesManage, row.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return row is null ? PeopleResult.NotFound : PeopleResult.Forbidden();
        }

        if (row.Status != "active")
        {
            return PeopleResult.Conflict(NotActive);
        }

        if (retire.RowVersion is { } v && v != row.RowVersion)
        {
            return PeopleResult.Conflict(Stale);
        }

        row.Status = "retired";
        EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: TypeBody(row));
    }

    public async Task<PeopleResult> TemplatesAsync(Guid? companyId, bool includeRetired, CancellationToken cancellationToken)
    {
        if (!await MayReadAsync(null, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (companyId is not { } company)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = ["errors.data.required"] });
        }

        if (!await MayReadAsync(company, cancellationToken).ConfigureAwait(false))
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { items = Array.Empty<object>() });
        }

        var rows = await db.Set<TaskTemplate>().AsNoTracking().Where(t => t.CompanyId == company && (t.Status == "active" || (includeRetired && t.Status == "retired")))
            .OrderBy(t => t.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = rows.Select(TemplateBody) });
    }

    public async Task<PeopleResult> TemplateAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await MayReadAsync(null, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<TaskTemplate>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
        return row is null || !await MayReadAsync(row.CompanyId, cancellationToken).ConfigureAwait(false) ? PeopleResult.NotFound : new PeopleResult(PeopleOutcome.Done, Body: TemplateBody(row));
    }

    public Task<PeopleResult> CreateTemplateAsync(TaskTemplateWrite write, CancellationToken cancellationToken) => SaveTemplateAsync(null, write, cancellationToken);

    public Task<PeopleResult> NewTemplateVersionAsync(Guid id, TaskTemplateWrite write, CancellationToken cancellationToken) => SaveTemplateAsync(id, write, cancellationToken);

    public async Task<PeopleResult> RetireTemplateAsync(Guid id, TaskSetupRetire retire, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(retire);
        var row = await db.Set<TaskTemplate>().FirstOrDefaultAsync(t => t.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await MayManageAsync(TaskPermissions.TemplatesManage, row.CompanyId, cancellationToken).ConfigureAwait(false))
        {
            return row is null ? PeopleResult.NotFound : PeopleResult.Forbidden();
        }

        if (row.Status != "active")
        {
            return PeopleResult.Conflict(NotActive);
        }

        if (retire.RowVersion is { } v && v != row.RowVersion)
        {
            return PeopleResult.Conflict(Stale);
        }

        row.Status = "retired";
        EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: TemplateBody(row));
    }

    public async Task<PeopleResult> ExportAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        if (companyId is not { } company)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = ["errors.data.required"] });
        }

        if (!await MayReadSetupAsync(TaskPermissions.TypesManage, company, cancellationToken).ConfigureAwait(false)
            || !await MayReadSetupAsync(TaskPermissions.TemplatesManage, company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var types = await db.Set<TaskType>().AsNoTracking().Where(t => t.CompanyId == company && t.Status == "active").OrderBy(t => t.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        var templates = await db.Set<TaskTemplate>().AsNoTracking().Where(t => t.CompanyId == company && t.Status == "active").OrderBy(t => t.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        var package = new JsonObject
        {
            ["format"] = PackageFormat,
            ["types"] = new JsonArray([.. types.Select(t => (JsonNode)PackageType(t))]),
            ["templates"] = new JsonArray([.. templates.Select(t => (JsonNode)PackageTemplate(t))]),
        };
        return new PeopleResult(PeopleOutcome.Done, Body: package);
    }

    public async Task<PeopleResult> ImportAsync(TaskSetupImport import, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(import);
        if (import.CompanyId is not { } company)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = ["errors.data.required"] });
        }

        if (!await MayManageAsync(TaskPermissions.TypesManage, company, cancellationToken).ConfigureAwait(false)
            || !await MayManageAsync(TaskPermissions.TemplatesManage, company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (import.Package is not { ValueKind: JsonValueKind.Object } package || !package.TryGetProperty("format", out var f) || f.GetString() != PackageFormat
            || !package.TryGetProperty("types", out var types) || types.ValueKind != JsonValueKind.Array
            || !package.TryGetProperty("templates", out var templates) || templates.ValueKind != JsonValueKind.Array || types.GetArrayLength() + templates.GetArrayLength() > 500)
        {
            return PeopleResult.Invalid(PackageInvalid);
        }

        var typeWrites = new List<TaskTypeWrite>();
        var templateWrites = new List<TaskTemplateWrite>();
        try
        {
            typeWrites.AddRange(types.EnumerateArray().Select(t => t.Deserialize<TaskTypeWrite>(JsonSerializerOptions.Web)! with { CompanyId = company, RowVersion = null }));
            templateWrites.AddRange(templates.EnumerateArray().Select(t => t.Deserialize<TaskTemplateWrite>(JsonSerializerOptions.Web)! with { CompanyId = company, RowVersion = null }));
        }
        catch (JsonException)
        {
            return PeopleResult.Invalid(PackageInvalid);
        }

        // Every entry is checked first; nothing is written unless all are valid (one transaction).
        var problems = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (w, i) in typeWrites.Select((w, i) => (w, i)))
        {
            foreach (var (k, v) in CheckType(w, true))
            {
                problems[$"types[{i}].{k}"] = v;
            }
        }

        var importedTypes = typeWrites.Select(t => t.Code).ToHashSet(StringComparer.Ordinal);
        foreach (var (w, i) in templateWrites.Select((w, i) => (w, i)))
        {
            foreach (var (k, v) in CheckTemplate(w, true))
            {
                problems[$"templates[{i}].{k}"] = v;
            }

            if (w.TypeCode is { } code && !importedTypes.Contains(code)
                && !await db.Set<TaskType>().AnyAsync(t => t.CompanyId == company && t.Code == code && t.Status == "active", cancellationToken).ConfigureAwait(false))
            {
                problems[$"templates[{i}].typeCode"] = [TypeUnknown];
            }
        }

        if (problems.Count > 0)
        {
            return PeopleResult.Fields(problems);
        }

        var activeTypes = await db.Set<TaskType>().AsNoTracking().Where(t => t.CompanyId == company && t.Status == "active").Select(t => t.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        var activeTemplates = await db.Set<TaskTemplate>().AsNoTracking().Where(t => t.CompanyId == company && t.Status == "active").Select(t => t.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        var plan = new
        {
            newTypes = typeWrites.Where(t => !activeTypes.Contains(t.Code!)).Select(t => t.Code).ToList(),
            newTypeVersions = typeWrites.Where(t => activeTypes.Contains(t.Code!)).Select(t => t.Code).ToList(),
            newTemplates = templateWrites.Where(t => !activeTemplates.Contains(t.Code!)).Select(t => t.Code).ToList(),
            newTemplateVersions = templateWrites.Where(t => activeTemplates.Contains(t.Code!)).Select(t => t.Code).ToList(),
        };
        if (import.Preview == true)
        {
            return new PeopleResult(PeopleOutcome.Done, Body: new { preview = true, plan });
        }

        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var now = clock.UtcNow;
            foreach (var w in typeWrites)
            {
                var current = await db.Set<TaskType>().FirstOrDefaultAsync(t => t.CompanyId == company && t.Code == w.Code && t.Status == "active", cancellationToken).ConfigureAwait(false);
                await WriteTypeAsync(current, w, now, cancellationToken).ConfigureAwait(false);
            }

            foreach (var w in templateWrites)
            {
                var current = await db.Set<TaskTemplate>().FirstOrDefaultAsync(t => t.CompanyId == company && t.Code == w.Code && t.Status == "active", cancellationToken).ConfigureAwait(false);
                await WriteTemplateAsync(current, w, now, cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { preview = false, plan });
    }

    // ================================================================== types

    private async Task<PeopleResult> SaveTypeAsync(Guid? previousId, TaskTypeWrite write, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        TaskType? previous = null;
        if (previousId is { } pid)
        {
            previous = await db.Set<TaskType>().FirstOrDefaultAsync(t => t.Id == pid, ct).ConfigureAwait(false);
            if (previous is null)
            {
                return PeopleResult.NotFound;
            }

            write = write with { CompanyId = previous.CompanyId, Code = previous.Code };
        }

        if (write.CompanyId is not { } company || !await MayManageAsync(TaskPermissions.TypesManage, company, ct).ConfigureAwait(false))
        {
            return write.CompanyId is null ? PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = ["errors.data.required"] }) : PeopleResult.Forbidden();
        }

        var problems = CheckType(write, previous is not null);
        if (problems.Count > 0)
        {
            return PeopleResult.Fields(problems);
        }

        if (previous is not null && (previous.Status != "active" || (write.RowVersion is { } v && v != previous.RowVersion)))
        {
            return PeopleResult.Conflict(previous.Status != "active" ? NotActive : Stale);
        }

        if (previous is null && await db.Set<TaskType>().AnyAsync(t => t.CompanyId == company && t.Code == write.Code, ct).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(CodeTaken);
        }

        var saved = await WriteTypeAsync(previous, write, clock.UtcNow, ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: TypeBody(saved));
    }

    private async Task<TaskType> WriteTypeAsync(TaskType? previous, TaskTypeWrite w, DateTimeOffset now, CancellationToken ct)
    {
        var lastVersion = previous is null ? 0 : await db.Set<TaskType>().Where(t => t.CompanyId == previous.CompanyId && t.Code == previous.Code).MaxAsync(t => t.VersionNo, ct).ConfigureAwait(false);
        if (previous is not null)
        {
            previous.Status = "superseded";
            EmploymentApplier.Bump(previous, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false); // the partial unique key on the active version frees the code before the new version is written
        }

        var row = new TaskType
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = w.CompanyId!.Value,
            Code = w.Code!.Trim(),
            VersionNo = lastVersion + 1,
            NameI18n = JsonDocument.Parse(w.Name!.Value.GetRawText()),
            Description = Clean(w.Description),
            LocationPolicy = JsonDocument.Parse(TaskLocationPolicy.Parse(w.LocationPolicy).Policy.ToJson().ToJsonString()),
            EvidenceRules = JsonDocument.Parse(TaskEvidenceRules.Parse(w.EvidenceRules).Rules.ToJson().ToJsonString()),
            Checkpoints = JsonDocument.Parse(TaskRules.CheckpointsJson(TaskRules.ParseCheckpoints(w.Checkpoints).Checkpoints).ToJsonString()),
            CheckpointsOrdered = w.CheckpointsOrdered == true,
            CompletionMode = w.CompletionMode ?? "each",
            ReviewerRule = w.ReviewerRule ?? "line_manager",
            FieldDuty = w.FieldDuty == true,
            EvidenceRetentionMonths = w.EvidenceRetentionMonths,
            PreviousTypeId = previous?.Id,
            Status = "active",
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
        };
        db.Add(row);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return row;
    }

    private static Dictionary<string, string[]> CheckType(TaskTypeWrite w, bool version)
    {
        var e = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!version && !ValidCode(w.Code))
        {
            e["code"] = [CodeInvalid];
        }

        if (!ValidName(w.Name))
        {
            e["name"] = [NameRequired];
        }

        if (TaskLocationPolicy.Parse(w.LocationPolicy).Problems.Count > 0)
        {
            e["locationPolicy"] = [TaskRules.LocationPolicyInvalid];
        }

        if (TaskEvidenceRules.Parse(w.EvidenceRules).Problems.Count > 0)
        {
            e["evidenceRules"] = [TaskRules.EvidenceRulesInvalid];
        }

        if (!TaskRules.ParseCheckpoints(w.Checkpoints).Valid)
        {
            e["checkpoints"] = [TaskRules.CheckpointsInvalid];
        }

        if (w.CompletionMode is { } m && !Modes.Contains(m))
        {
            e["completionMode"] = [ModeInvalid];
        }

        if (w.ReviewerRule is { } r && !ReviewerRules.Contains(r))
        {
            e["reviewerRule"] = [ReviewerRuleInvalid];
        }

        if (w.EvidenceRetentionMonths is { } months && months is < 1 or > 240)
        {
            e["evidenceRetentionMonths"] = [RetentionInvalid];
        }

        if (w.Description is { Length: > 2000 })
        {
            e["description"] = [TaskStateMachine.TextTooLong];
        }

        return e;
    }

    // ================================================================== templates

    private async Task<PeopleResult> SaveTemplateAsync(Guid? previousId, TaskTemplateWrite write, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        TaskTemplate? previous = null;
        if (previousId is { } pid)
        {
            previous = await db.Set<TaskTemplate>().FirstOrDefaultAsync(t => t.Id == pid, ct).ConfigureAwait(false);
            if (previous is null)
            {
                return PeopleResult.NotFound;
            }

            write = write with { CompanyId = previous.CompanyId, Code = previous.Code };
        }

        if (write.CompanyId is not { } company || !await MayManageAsync(TaskPermissions.TemplatesManage, company, ct).ConfigureAwait(false))
        {
            return write.CompanyId is null ? PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = ["errors.data.required"] }) : PeopleResult.Forbidden();
        }

        var problems = CheckTemplate(write, previous is not null);
        if (write.TypeCode is { } code && !await db.Set<TaskType>().AnyAsync(t => t.CompanyId == company && t.Code == code && t.Status == "active", ct).ConfigureAwait(false))
        {
            problems["typeCode"] = [TypeUnknown];
        }

        if (problems.Count > 0)
        {
            return PeopleResult.Fields(problems);
        }

        if (previous is not null && (previous.Status != "active" || (write.RowVersion is { } v && v != previous.RowVersion)))
        {
            return PeopleResult.Conflict(previous.Status != "active" ? NotActive : Stale);
        }

        if (previous is null && await db.Set<TaskTemplate>().AnyAsync(t => t.CompanyId == company && t.Code == write.Code, ct).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(CodeTaken);
        }

        var saved = await WriteTemplateAsync(previous, write, clock.UtcNow, ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: TemplateBody(saved));
    }

    private async Task<TaskTemplate> WriteTemplateAsync(TaskTemplate? previous, TaskTemplateWrite w, DateTimeOffset now, CancellationToken ct)
    {
        var lastVersion = previous is null ? 0 : await db.Set<TaskTemplate>().Where(t => t.CompanyId == previous.CompanyId && t.Code == previous.Code).MaxAsync(t => t.VersionNo, ct).ConfigureAwait(false);
        if (previous is not null)
        {
            previous.Status = "superseded";
            EmploymentApplier.Bump(previous, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        var row = new TaskTemplate
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = w.CompanyId!.Value,
            Code = w.Code!.Trim(),
            VersionNo = lastVersion + 1,
            NameI18n = JsonDocument.Parse(w.Name!.Value.GetRawText()),
            TypeCode = w.TypeCode!,
            Title = w.Title!.Trim(),
            Instructions = Clean(w.Instructions),
            Deliverables = Clean(w.Deliverables),
            Priority = w.Priority ?? "normal",
            ExpectedMinutes = w.ExpectedMinutes,
            Checkpoints = w.Checkpoints is { ValueKind: JsonValueKind.Array } ? JsonDocument.Parse(TaskRules.CheckpointsJson(TaskRules.ParseCheckpoints(w.Checkpoints).Checkpoints).ToJsonString()) : null,
            EvidenceRules = w.EvidenceRules is { ValueKind: JsonValueKind.Object } ? JsonDocument.Parse(TaskEvidenceRules.Parse(w.EvidenceRules).Rules.ToJson().ToJsonString()) : null,
            ReviewerRule = w.ReviewerRule,
            PreviousTemplateId = previous?.Id,
            Status = "active",
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
        };
        db.Add(row);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return row;
    }

    private static Dictionary<string, string[]> CheckTemplate(TaskTemplateWrite w, bool version)
    {
        var e = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!version && !ValidCode(w.Code))
        {
            e["code"] = [CodeInvalid];
        }

        if (!ValidName(w.Name))
        {
            e["name"] = [NameRequired];
        }

        if (!ValidCode(w.TypeCode))
        {
            e["typeCode"] = [TypeUnknown];
        }

        if (string.IsNullOrWhiteSpace(w.Title) || w.Title.Trim().Length > TaskRules.MaxTitle)
        {
            e["title"] = [TitleRequired];
        }

        if (w.Priority is { } p && !Priorities.Contains(p))
        {
            e["priority"] = [PriorityInvalid];
        }

        if (w.ExpectedMinutes is { } minutes && minutes is < 1 or > 100_000)
        {
            e["expectedMinutes"] = [MinutesInvalid];
        }

        if (w.Checkpoints is { ValueKind: not JsonValueKind.Null } && !TaskRules.ParseCheckpoints(w.Checkpoints).Valid)
        {
            e["checkpoints"] = [TaskRules.CheckpointsInvalid];
        }

        if (w.EvidenceRules is { ValueKind: not JsonValueKind.Null } && TaskEvidenceRules.Parse(w.EvidenceRules).Problems.Count > 0)
        {
            e["evidenceRules"] = [TaskRules.EvidenceRulesInvalid];
        }

        if (w.ReviewerRule is { } r && !ReviewerRules.Contains(r))
        {
            e["reviewerRule"] = [ReviewerRuleInvalid];
        }

        if (w.Instructions is { Length: > 20_000 } || w.Deliverables is { Length: > 20_000 })
        {
            e["instructions"] = [TaskStateMachine.TextTooLong];
        }

        return e;
    }

    // ================================================================== shared

    internal static bool ValidCode(string? code) =>
        code is { Length: > 0 and <= 40 } && code.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '-' or '.') && char.IsAsciiLetterLower(code[0]);

    private static bool ValidName(JsonElement? name) =>
        name is { ValueKind: JsonValueKind.Object } n && n.TryGetProperty("en", out var en) && en.ValueKind == JsonValueKind.String && en.GetString()!.Trim() is { Length: > 0 and <= 200 }
        && n.EnumerateObject().All(p => p.Name is { Length: >= 2 and <= 3 } && p.Value.ValueKind == JsonValueKind.String && p.Value.GetString()!.Length <= 200);

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>Whether the caller works with tasks: of this company (S1.84c, R-2600), or anywhere when none is named (the first refusal).</summary>
    private async Task<bool> MayReadAsync(Guid? company, CancellationToken ct)
    {
        foreach (var p in new[] { TaskPermissions.TypesManage, TaskPermissions.TemplatesManage, TaskPermissions.Create, TaskPermissions.Read })
        {
            if (company is null ? await permissions.HasPermissionAsync(p, ct).ConfigureAwait(false) : await caller.CoversCompanyAsync(p, company, ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The permission, its data scope on the company, and a company of this customer (an id of anywhere else is refused, never a failed save).</summary>
    /// <summary>The permission and the company scope; a write also needs the company to exist (a company of another customer is refused, never a key error).</summary>
    private async Task<bool> MayManageAsync(string permission, Guid companyId, CancellationToken ct) =>
        await MayReadSetupAsync(permission, companyId, ct).ConfigureAwait(false)
        && (await db.Database.SqlQuery<Guid>($"select id as \"Value\" from org.companies where id = {companyId} and not is_deleted").ToListAsync(ct).ConfigureAwait(false)).Count > 0;

    /// <summary>The permission and the company scope only: a read of a company this customer does not have finds nothing (the export answers an empty package).</summary>
    private async Task<bool> MayReadSetupAsync(string permission, Guid companyId, CancellationToken ct) =>
        await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false)
        && (permission == TaskPermissions.TypesManage
            ? await scope.AllowsAsync(new TaskType { CompanyId = companyId }, TaskTypeAccess.Scope, "manage", Source, ct).ConfigureAwait(false)
            : await scope.AllowsAsync(new TaskTemplate { CompanyId = companyId }, TaskTemplateAccess.Scope, "manage", Source, ct).ConfigureAwait(false));

    internal static object TypeBody(TaskType t) => new
    {
        id = t.Id,
        companyId = t.CompanyId,
        code = t.Code,
        versionNo = t.VersionNo,
        name = t.NameI18n.RootElement,
        description = t.Description,
        locationPolicy = t.LocationPolicy.RootElement,
        evidenceRules = t.EvidenceRules.RootElement,
        checkpoints = t.Checkpoints.RootElement,
        checkpointsOrdered = t.CheckpointsOrdered,
        completionMode = t.CompletionMode,
        reviewerRule = t.ReviewerRule,
        fieldDuty = t.FieldDuty,
        evidenceRetentionMonths = t.EvidenceRetentionMonths,
        status = t.Status,
        rowVersion = t.RowVersion,
    };

    internal static object TemplateBody(TaskTemplate t) => new
    {
        id = t.Id,
        companyId = t.CompanyId,
        code = t.Code,
        versionNo = t.VersionNo,
        name = t.NameI18n.RootElement,
        typeCode = t.TypeCode,
        title = t.Title,
        instructions = t.Instructions,
        deliverables = t.Deliverables,
        priority = t.Priority,
        expectedMinutes = t.ExpectedMinutes,
        checkpoints = t.Checkpoints?.RootElement,
        evidenceRules = t.EvidenceRules?.RootElement,
        reviewerRule = t.ReviewerRule,
        status = t.Status,
        rowVersion = t.RowVersion,
    };

    private static JsonObject PackageType(TaskType t) => new()
    {
        ["code"] = t.Code,
        ["name"] = JsonNode.Parse(t.NameI18n.RootElement.GetRawText()),
        ["description"] = t.Description,
        ["locationPolicy"] = JsonNode.Parse(t.LocationPolicy.RootElement.GetRawText()),
        ["evidenceRules"] = JsonNode.Parse(t.EvidenceRules.RootElement.GetRawText()),
        ["checkpoints"] = JsonNode.Parse(t.Checkpoints.RootElement.GetRawText()),
        ["checkpointsOrdered"] = t.CheckpointsOrdered,
        ["completionMode"] = t.CompletionMode,
        ["reviewerRule"] = t.ReviewerRule,
        ["fieldDuty"] = t.FieldDuty,
        ["evidenceRetentionMonths"] = t.EvidenceRetentionMonths,
    };

    private static JsonObject PackageTemplate(TaskTemplate t) => new()
    {
        ["code"] = t.Code,
        ["name"] = JsonNode.Parse(t.NameI18n.RootElement.GetRawText()),
        ["typeCode"] = t.TypeCode,
        ["title"] = t.Title,
        ["instructions"] = t.Instructions,
        ["deliverables"] = t.Deliverables,
        ["priority"] = t.Priority,
        ["expectedMinutes"] = t.ExpectedMinutes,
        ["checkpoints"] = t.Checkpoints is null ? null : JsonNode.Parse(t.Checkpoints.RootElement.GetRawText()),
        ["evidenceRules"] = t.EvidenceRules is null ? null : JsonNode.Parse(t.EvidenceRules.RootElement.GetRawText()),
        ["reviewerRule"] = t.ReviewerRule,
    };
}
