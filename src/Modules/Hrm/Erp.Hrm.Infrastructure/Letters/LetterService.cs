using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Letters;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Letters;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Settlements;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Contracts.Numbering;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Letters;

/// <summary>
/// Letters (slice S1.24b Build items 5 to 8; FR-HRM-DOC-04, -05, -07, -08, FR-XM-05, -06, -32). A draft freezes the merge values of its type into the letter; a type that needs
/// approval goes through the workflow (document type <c>hrm.letter</c>, or <c>hrm.salary_letter</c> when it states the salary; nobody approves their own); issuing gives the gap-free number first (committed, so the PDF can print it),
/// then makes and stores the PDF, then marks the letter issued and tells the employee; a cancelled letter keeps its number as void and may be reissued.
/// Self-service requests of a "self-service, no approval" type are made and issued at once.
/// The salary (G9, CR-235, R-3301 to R-3305): a type states it always, when the maker may see it for this person, or never; a letter that states it is made, read, printed, approved and issued only by
/// somebody whose rights and field rules show that person's salary, and by nobody once it is no longer true. It keeps the salary fields its text prints and no other (R-3523). The maker's own words (R-3306) are the only part of a draft
/// that changes. Nobody makes, words, sends, issues or cancels a letter about themselves, except the self-service one without own words (R-3524).
/// </summary>
internal sealed class LetterService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ISensitiveAccessLog accessLog,
    ISettings settings,
    IOptionListAdministration lists,
    ITemplateDocuments templates,
    INumberAllocator numbers,
    INumberVoids voids,
    IWorkflowService workflow,
    LetterAccess access,
    LetterIssuing issuing,
    LetterMergeFields merge,
    LetterTypes letterTypes,
    EmploymentApplier applier,
    IRecordFiles recordFiles,
    IAttachmentReader files) : ILetterService
{
    private const int MostRows = 2000;
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    // ------------------------------------------------------------------ reads

    public async Task<PeopleResult> ListAsync(LetterQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(LetterPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var q = await scope.ApplyAsync(db.Set<EmployeeLetter>().AsNoTracking(), EmployeeLetterAccess.Scope, "read", access.Source, cancellationToken).ConfigureAwait(false);
        var user = actor.UserId;
        if (query.EmploymentId is { } employmentId)
        {
            q = q.Where(l => l.EmploymentId == employmentId);
        }

        if (query.Mine || query.ToAcknowledge)
        {
            q = q.Where(l => db.Set<Employment>().Any(e => e.Id == l.EmploymentId && e.UserRef == user));
        }

        if (query.ToAcknowledge)
        {
            q = q.Where(l => l.Status == LetterStatuses.Issued);
        }

        if (!string.IsNullOrEmpty(query.Status))
        {
            q = q.Where(l => l.Status == query.Status);
        }

        if (!string.IsNullOrEmpty(query.LetterType))
        {
            q = q.Where(l => l.LetterType == query.LetterType);
        }

        var all = await q.OrderByDescending(l => l.CreatedAt).ThenBy(l => l.Id).Take(MostRows).ToListAsync(cancellationToken).ConfigureAwait(false);
        var visible = await access.VisibleAsync(all, cancellationToken).ConfigureAwait(false);
        var closed = await access.OnlyCancelledAsync(all, visible, cancellationToken).ConfigureAwait(false);
        var shown = visible.Select(l => l.Id).ToHashSet();
        var seen = closed.Count == 0 ? visible : [.. all.Where(l => shown.Contains(l.Id) || closed.Contains(l.Id))];
        var pageSize = Math.Clamp(query.PageSize <= 0 ? 50 : query.PageSize, 1, 200);
        var page = Math.Max(1, query.Page);
        var rows = seen.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new LetterPage([.. (await EntriesAsync(rows, cancellationToken).ConfigureAwait(false)).Select(e => closed.Contains(e.Id) ? e with { CancelOnly = true } : e)], seen.Count));
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await VisibleRowAsync(id, "read", false, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        // Every view of somebody else's letter, and of a salary letter also one's own, is in the access log before the answer (FR-HRM-DOC-08, G9, R-3526).
        if (row.ContainsSalary || !await access.IsAboutSelfAsync(row.EmploymentId, cancellationToken).ConfigureAwait(false))
        {
            await accessLog.RecordAsync(LetterEvents.OwnerType, row.Id, ["data"], "view", 1, cancellationToken).ConfigureAwait(false);
        }

        var entry = (await EntriesAsync([row], cancellationToken).ConfigureAwait(false))[0];
        var stored = await templates.FindStoredAsync(LetterEvents.OwnerType, row.Id, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new LetterDetail(entry, await ShownDataAsync(row, cancellationToken).ConfigureAwait(false), stored));
    }

    /// <summary>The kept values as they are read: of the salary what the letter prints (R-3523).</summary>
    private async Task<JsonElement> ShownDataAsync(EmployeeLetter row, CancellationToken ct)
    {
        if (!row.ContainsSalary)
        {
            return row.Data.RootElement.Clone();
        }

        var data = JsonNode.Parse(row.Data.RootElement.GetRawText())!.AsObject();
        LetterRules.Show(data, await PrintedAsync(row.TemplateId, ct).ConfigureAwait(false), await letterTypes.TellsComingRaiseAsync(row.LetterType, ct).ConfigureAwait(false),
            await applier.TodayAsync(row.CompanyId, row.IssuedAt ?? clock.UtcNow, ct).ConfigureAwait(false));
        return JsonSerializer.SerializeToElement(data);
    }

    public async Task<bool> ShowsSalaryAsync(Guid id, CancellationToken cancellationToken) =>
        await VisibleRowAsync(id, "read", false, cancellationToken).ConfigureAwait(false) is { ContainsSalary: true };

    public async Task<PeopleResult> PreviewAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await VisibleRowAsync(id, "read", false, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        // An issued letter is the file that was issued: made again it would say what today's template says (FR-XM-05, R-3307).
        if (row.GeneratedDocumentId is not null)
        {
            var stored = await recordFiles.CurrentAsync(LetterEvents.OwnerType, row.Id, null, cancellationToken).ConfigureAwait(false);
            if (stored.Count == 0)
            {
                return PeopleResult.Conflict(LetterErrors.FileGone);
            }

            try
            {
                return new PeopleResult(PeopleOutcome.Done, Body: (await files.ReadAsync(stored[0], cancellationToken).ConfigureAwait(false)).Content);
            }
            catch (AttachmentUploadException ex)
            {
                return ex.Status switch { 403 => PeopleResult.Forbidden(ex.ErrorKey), 404 => PeopleResult.NotFound, _ => PeopleResult.Conflict(ex.ErrorKey) };
            }
        }

        try
        {
            var preview = await templates.RenderAsync(row.TemplateId, row.Id, cancellationToken).ConfigureAwait(false);
            return preview.Pdf is null ? PeopleResult.Conflict(LetterErrors.RenderFailed) : new PeopleResult(PeopleOutcome.Done, Body: preview.Pdf);
        }
        catch (TemplateDocumentException ex)
        {
            return Refused(ex);
        }
    }

    // ------------------------------------------------------------------ drafts

    public async Task<PeopleResult> DraftAsync(LetterDraftInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(LetterPermissions.Create, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (employment, failure) = await EmploymentAsync(input.EmploymentId, "create", cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return failure!;
        }

        var (type, typeFailure) = await ActiveTypeAsync(input.LetterType, cancellationToken).ConfigureAwait(false);
        if (type is null)
        {
            return typeFailure!;
        }

        if (await MayNotMakeAsync(employment, type, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        return await MakeDraftAsync(employment, type, input.Language, input.SourceEventId is { } e ? "employment_event" : null, input.SourceEventId, null, cancellationToken, text: input.Text).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ProposeForEventAsync(Guid employmentEventId, string? language, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LetterPermissions.Create, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var evt = await db.Set<EmploymentEvent>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentEventId, cancellationToken).ConfigureAwait(false);
        if (evt is null)
        {
            return PeopleResult.NotFound;
        }

        var (employment, failure) = await EmploymentAsync(evt.EmploymentId, "create", cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return failure!;
        }

        var types = await letterTypes.ByCodeAsync(cancellationToken).ConfigureAwait(false);
        var type = types.Values.Where(t => t.IsActive && t.EventKinds.Contains(evt.Kind)).OrderBy(t => t.Code, StringComparer.Ordinal).FirstOrDefault();
        if (type is null)
        {
            return PeopleResult.Conflict(LetterErrors.EventHasNoLetter);
        }

        if (await MayNotMakeAsync(employment, type, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        return await MakeDraftAsync(employment, type, language, "employment_event", evt.Id, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Why the caller does not make a letter of the type for this person, also by a reissue (R-3526): it is about themselves, it is one of HR's, or it must state a salary they may not see (FR-HRM-DOC-08).</summary>
    private async Task<PeopleResult?> MayNotMakeAsync(Employment employment, LetterTypeView type, CancellationToken ct) =>
        await access.IsAboutSelfAsync(employment.Id, ct).ConfigureAwait(false) ? PeopleResult.Forbidden(LetterErrors.OwnLetter)
        : !await access.MakesAsync(employment, type, ct).ConfigureAwait(false) ? PeopleResult.Fields(new Dictionary<string, string[]> { ["letterType"] = [LetterErrors.TypeUnknown] })
        : type.Salary == LetterSalaryRules.Required && !await access.HasSalaryRightAsync(employment, ct).ConfigureAwait(false) ? PeopleResult.Forbidden(LetterErrors.SalaryRight)
        : null;

    public async Task<PeopleResult> RequestAsync(string letterType, string? language, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LetterPermissions.Request, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (employment, failure) = await EmploymentAsync(null, "read", cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return failure!;
        }

        var (type, typeFailure) = await ActiveTypeAsync(letterType, cancellationToken).ConfigureAwait(false);
        if (type is null)
        {
            return typeFailure!;
        }

        // The person asks for a letter about themselves: what it states is their own salary, which they see once it is issued (R-3304). A draft shows them nothing.
        var made = await MakeDraftAsync(employment, type, language, "service_request", null, null, cancellationToken, service: true).ConfigureAwait(false);
        if (made.Outcome != PeopleOutcome.Created)
        {
            return made;
        }

        var entry = (LetterEntry)made.Body!;
        if (type.SelfService)
        {
            return await IssueCoreAsync(entry.Id, entry.RowVersion, service: true, cancellationToken).ConfigureAwait(false);
        }

        // Any other type is routed to HR, who see the draft and take it from there.
        var row = await db.Set<EmployeeLetter>().AsNoTracking().FirstAsync(l => l.Id == entry.Id, cancellationToken).ConfigureAwait(false);
        applier.RaiseFor(row.ContainsSalary ? LetterEvents.SalaryRequested : LetterEvents.Requested, "hrm.employee_letter", row.Id, clock.UtcNow, actor.UserId, Payload(row, employment, type, null));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return made;
    }

    private async Task<PeopleResult> MakeDraftAsync(Employment employment, LetterTypeView type, string? language, string? sourceType, Guid? sourceId, Guid? replaces, CancellationToken ct, bool service = false, string? text = null)
    {
        var lang = language?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(lang))
        {
            var setting = (await settings.GetAsync(LetterEvents.LanguageSetting, new SettingContext(employment.CompanyId, null), ct).ConfigureAwait(false)).Value;
            lang = setting.ValueKind == JsonValueKind.String ? setting.GetString() : LetterRules.English;
        }

        if (!LetterRules.IsLanguage(lang))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["language"] = [LetterErrors.LanguageInvalid] });
        }

        TemplateView? template;
        try
        {
            template = await templates.FindActiveAsync(LetterRules.TemplateCode(type.Code), lang!, LetterEvents.OwnerType, employment.CompanyId, ct).ConfigureAwait(false);
        }
        catch (TemplateDocumentException ex)
        {
            return Refused(ex);
        }

        if (template is null)
        {
            return PeopleResult.Conflict(LetterErrors.NoTemplate);
        }

        var now = clock.UtcNow;
        var today = await applier.TodayAsync(employment.CompanyId, now, ct).ConfigureAwait(false);
        if (sourceType == "employment_event" && sourceId is { } eventId
            && !await db.Set<EmploymentEvent>().AsNoTracking().AnyAsync(e => e.Id == eventId && e.EmploymentId == employment.Id, ct).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(LetterErrors.NoEvent);
        }

        if (await PrintedAsync(template.Id, ct).ConfigureAwait(false) is not { } printed)
        {
            return PeopleResult.Conflict(LetterErrors.NoTemplate);
        }

        // A letter that must state the salary is refused when its text would not print it (R-3522); one an employee asked for waits for HR, who are told the same.
        if (LetterRules.MustPrintSalary(type, merge.Fields) && (!service || type.SelfService) && !LetterRules.PrintsSalary(printed, merge.Fields))
        {
            return PeopleResult.Conflict(LetterErrors.SalaryNotPrinted);
        }

        var words = LetterRules.CleanText(text);
        if (words is not null && await TextProblemAsync(words, template.Id, ct).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        // With the salary: always, when the maker may see this person's, or never (R-3301). An employee's own request takes it only where the letter is nothing without it.
        var withSalary = type.Salary == LetterSalaryRules.Required
            || (type.Salary == LetterSalaryRules.Optional && !service && await access.HasSalaryRightAsync(employment, ct).ConfigureAwait(false));
        var sourceEvent = sourceType == "employment_event" ? sourceId : null;
        var flat = await merge.ValuesAsync(employment, LetterRules.FieldsOf(type, withSalary, merge.Fields, printed), lang!, today, sourceEvent, ct, LetterRules.TellsComingRaise(type.Code, type.EventKinds)).ConfigureAwait(false);
        var states = withSalary && LetterRules.StatesSalary(flat, merge.Fields);
        if (withSalary && !states)
        {
            if (type.Salary == LetterSalaryRules.Required && (!service || type.SelfService))
            {
                return PeopleResult.Conflict(LetterErrors.NoSalary);
            }

            // No salary is recorded: nothing of it is kept. A certificate an employee asked for waits for HR like this and is not issued so.
            flat = await merge.ValuesAsync(employment, LetterRules.FieldsOf(type, false, merge.Fields, printed), lang!, today, sourceEvent, ct).ConfigureAwait(false);
        }

        if (words is not null)
        {
            flat[LetterRules.TextField] = words;
        }

        var id = Guid.CreateVersion7(now);
        var row = new EmployeeLetter
        {
            Id = id,
            CompanyId = employment.CompanyId,
            LetterNo = LetterRules.Placeholder(id),
            EmploymentId = employment.Id,
            TemplateId = template.Id,
            LetterType = type.Code,
            Language = lang,
            ReplacesLetterId = replaces,
            Data = JsonSerializer.SerializeToDocument(LetterRules.Nest(flat)),
            ContainsSalary = states,
            SourceType = sourceType,
            SourceId = sourceId,
            Status = LetterStatuses.Draft,
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
            RowVersion = 1,
        };
        if (!service && !await access.InScopeAsync(row, "create", ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        db.Add(row);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }

        return new PeopleResult(PeopleOutcome.Created, Body: (await EntriesAsync([row], ct).ConfigureAwait(false))[0]);
    }

    // ------------------------------------------------------------------ approval and issue

    public async Task<PeopleResult> SubmitAsync(Guid id, long? rowVersion, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LetterPermissions.Update, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (rowVersion is not { } expected)
        {
            return PeopleResult.Invalid(PersonService.RowVersionRequired);
        }

        var row = await VisibleRowAsync(id, "update", true, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        if (row.RowVersion != expected)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        if (row.Status != LetterStatuses.Draft)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(LetterErrors.WrongStatus);
        }

        var types = await letterTypes.ByCodeAsync(cancellationToken).ConfigureAwait(false);
        if (!types.TryGetValue(row.LetterType, out var type))
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(LetterErrors.TypeUnknown);
        }

        if (!type.NeedsApproval)
        {
            db.ChangeTracker.Clear();
            return await IssueCoreAsync(id, expected, service: false, cancellationToken).ConfigureAwait(false);
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == row.EmploymentId, cancellationToken).ConfigureAwait(false);
        if (await UnfinishedAsync(row, type, employment, cancellationToken).ConfigureAwait(false) is { } unfinished)
        {
            db.ChangeTracker.Clear();
            return unfinished;
        }

        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["company"] = JsonSerializer.SerializeToElement(row.CompanyId.ToString()),
            ["letter_type"] = JsonSerializer.SerializeToElement(type.Code),
            ["letter_label"] = JsonSerializer.SerializeToElement(type.Label.TryGetValue("en", out var en) ? en : type.Code),
            ["employment"] = JsonSerializer.SerializeToElement(employment.Id.ToString()),
            ["employee_no"] = JsonSerializer.SerializeToElement(employment.EmployeeNo),
        };
        // Every user of the person is a subject, so that nobody decides about themselves through another employment (R-3524).
        var subjects = await db.Set<Employment>().AsNoTracking().Where(e => e.PersonId == employment.PersonId && e.UserRef != null).Select(e => e.UserRef!.Value).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
        if (employment.UserRef is { } subject)
        {
            values["employee"] = JsonSerializer.SerializeToElement(subject.ToString());
        }

        // A letter that states the salary is a type of its own, decided by payroll: its name says that it does, never how much (R-3303).
        var document = row.ContainsSalary ? LetterEvents.SalaryDocumentType : LetterEvents.DocumentType;
        var again = row.WorkflowInstanceId is not null;
        try
        {
            var strategy = db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                var started = again
                    ? await workflow.ResubmitAsync(document, row.Id, values, tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false)
                    : await workflow.StartAsync(new WorkflowStartRequest(document, row.Id, row.CompanyId, subjects, values), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
                row.WorkflowInstanceId = started.InstanceId;
                row.Status = LetterStatuses.PendingApproval;
                EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey, ex.Details.Count == 0 ? null : new Dictionary<string, object?> { ["details"] = ex.Details });
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        return new PeopleResult(PeopleOutcome.Pending, Body: (await EntriesAsync([row], cancellationToken).ConfigureAwait(false))[0]);
    }

    public async Task<PeopleResult> IssueAsync(Guid id, long? rowVersion, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LetterPermissions.Issue, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return await IssueCoreAsync(id, rowVersion, service: false, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PeopleResult> IssueCoreAsync(Guid id, long? rowVersion, bool service, CancellationToken ct)
    {
        if (rowVersion is not { } expected)
        {
            return PeopleResult.Invalid(PersonService.RowVersionRequired);
        }

        db.ChangeTracker.Clear();
        EmployeeLetter? row;
        if (service)
        {
            row = await db.Set<EmployeeLetter>().FirstOrDefaultAsync(l => l.Id == id, ct).ConfigureAwait(false);
            if (row is null || !await access.IsOwnAsync(row.EmploymentId, ct).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }
        }
        else
        {
            row = await VisibleRowAsync(id, "update", true, ct).ConfigureAwait(false);
            if (row is null)
            {
                return PeopleResult.NotFound;
            }
        }

        if (row.RowVersion != expected)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        var types = await letterTypes.ByCodeAsync(ct).ConfigureAwait(false);
        if (!types.TryGetValue(row.LetterType, out var type))
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(LetterErrors.TypeUnknown);
        }

        if (row.Status == LetterStatuses.PendingApproval)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(LetterErrors.NotApproved);
        }

        if (row.Status == LetterStatuses.Draft && type.NeedsApproval || row.Status is not (LetterStatuses.Draft or LetterStatuses.Approved))
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(row.Status == LetterStatuses.Draft ? LetterErrors.NeedsApproval : LetterErrors.WrongStatus);
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == row.EmploymentId, ct).ConfigureAwait(false);
        if (row.ContainsSalary && !service && !await access.HasSalaryRightAsync(employment, ct).ConfigureAwait(false))
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Forbidden(LetterErrors.SalaryRight);
        }

        if (await UnfinishedAsync(row, type, employment, ct).ConfigureAwait(false) is { } unfinished)
        {
            db.ChangeTracker.Clear();
            return unfinished;
        }

        var letterId = row.Id;
        var templateId = row.TemplateId;

        // Step 1: the gap-free number, committed first so the printed letter shows it. A letter that holds a number but failed to print keeps it for the next try.
        if (LetterRules.IsPlaceholder(row.LetterNo))
        {
            var strategy = db.Database.CreateExecutionStrategy();
            var raced = false;
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.letter:" + letterId.ToString("D")}, 0))", ct).ConfigureAwait(false);
                var fresh = await db.Set<EmployeeLetter>().FirstAsync(l => l.Id == letterId, ct).ConfigureAwait(false);
                if (fresh.RowVersion != expected || !LetterRules.IsPlaceholder(fresh.LetterNo))
                {
                    raced = true;
                    return;
                }

                var today = await applier.TodayAsync(fresh.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
                fresh.LetterNo = await numbers.AssignAsync(new NumberRequest(LetterEvents.NumberType, fresh.CompanyId, null, today), tx.GetDbTransaction(), ct).ConfigureAwait(false);
                EmploymentApplier.Bump(fresh, clock.UtcNow, actor.UserId);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                expected = fresh.RowVersion;
            }).ConfigureAwait(false);
            if (raced)
            {
                db.ChangeTracker.Clear();
                return PeopleResult.Conflict(PersonService.Concurrency);
            }
        }

        // Step 2: the PDF, made and stored against the letter by the template service.
        GeneratedDocumentInfo info;
        try
        {
            using var _ = issuing.Begin(letterId);
            info = await templates.GenerateAsync(new GenerateRequest(templateId, letterId), ct).ConfigureAwait(false);
        }
        catch (TemplateDocumentException ex)
        {
            db.ChangeTracker.Clear();
            return Refused(ex);
        }

        // Step 3: issued.
        db.ChangeTracker.Clear();
        var issued = await db.Set<EmployeeLetter>().FirstAsync(l => l.Id == letterId, ct).ConfigureAwait(false);
        if (issued.RowVersion != expected)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        var now = clock.UtcNow;
        var emailOn = await EmailOnAsync(issued.CompanyId, ct).ConfigureAwait(false);
        issued.GeneratedDocumentId = info.Id;
        issued.Status = LetterStatuses.Issued;
        issued.IssuedAt = now;
        issued.EmailedAt = emailOn && employment.UserRef is not null ? now : null;
        EmploymentApplier.Bump(issued, now, actor.UserId);
        await SettlementLetters.TakeAsync(db, issued, now, actor.UserId, ct).ConfigureAwait(false);
        applier.RaiseFor(LetterEvents.Issued, "hrm.employee_letter", issued.Id, now, actor.UserId, Payload(issued, employment, type, emailOn ? employment.UserRef : null));
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: (await EntriesAsync([issued], ct).ConfigureAwait(false))[0]);
    }

    // ------------------------------------------------------------------ cancel, reissue, acknowledge

    public async Task<PeopleResult> CancelAsync(Guid id, LetterCancel request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(LetterPermissions.Cancel, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (request.RowVersion is not { } expected)
        {
            return PeopleResult.Invalid(PersonService.RowVersionRequired);
        }

        var (row, onlyCancel) = await CancellableRowAsync(id, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        if (row.RowVersion != expected)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        if (!LetterRules.CanCancel(row.Status))
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(LetterErrors.WrongStatus);
        }

        var reason = request.Reason?.Trim();
        var numbered = !LetterRules.IsPlaceholder(row.LetterNo);
        if (string.IsNullOrEmpty(reason) && (numbered || request.Reissue))
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [LetterErrors.ReasonRequired] });
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == row.EmploymentId, cancellationToken).ConfigureAwait(false);
        var types = await letterTypes.ByCodeAsync(cancellationToken).ConfigureAwait(false);
        if (await access.IsAboutSelfAsync(row.EmploymentId, cancellationToken).ConfigureAwait(false))
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Forbidden(LetterErrors.OwnLetter);
        }

        // A reissue makes a letter, so it asks what making one asks, before anything is cancelled (R-3526); it copies the maker's words, so nobody asks for one of a letter they may not read.
        types.TryGetValue(row.LetterType, out var type);
        if (request.Reissue)
        {
            var refused = type is not { IsActive: true } ? PeopleResult.Conflict(LetterErrors.TypeUnknown)
                : onlyCancel ? PeopleResult.Forbidden(LetterErrors.SalaryRight)
                : !await access.InScopeAsync(row, "create", cancellationToken).ConfigureAwait(false) ? PeopleResult.Forbidden()
                : await MayNotMakeAsync(employment, type, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                db.ChangeTracker.Clear();
                return refused;
            }
        }

        // The leaver has accepted the final settlement with this letter: it stays (R-3521).
        if (await SettlementLetters.AcceptedAsync(db, row, cancellationToken).ConfigureAwait(false))
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(LetterErrors.SettlementAccepted);
        }

        var wasIssued = row.Status is LetterStatuses.Issued or LetterStatuses.Acknowledged;
        var now = clock.UtcNow;
        try
        {
            var strategy = db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                row.Status = LetterStatuses.Cancelled;
                row.CancelledAt = now;
                row.CancelReason = reason;
                EmploymentApplier.Bump(row, now, actor.UserId);
                if (numbered)
                {
                    await voids.RecordAsync(new VoidRequest(LetterEvents.NumberType, row.CompanyId, null, row.LetterNo, reason!, row.Id), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
                }

                if (wasIssued && type is not null)
                {
                    applier.RaiseFor(LetterEvents.Cancelled, "hrm.employee_letter", row.Id, now, actor.UserId, Payload(row, employment, type, employment.UserRef));
                }

                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await SettlementLetters.LetGoAsync(db, row, now, actor.UserId, cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }

        var cancelled = (await EntriesAsync([row], cancellationToken).ConfigureAwait(false))[0];
        if (!request.Reissue)
        {
            return new PeopleResult(PeopleOutcome.Done, Body: cancelled);
        }

        var draft = await MakeDraftAsync(employment, type!, row.Language, row.SourceType, row.SourceId, row.Id, cancellationToken, text: TextOf(row)).ConfigureAwait(false);
        return draft.Outcome == PeopleOutcome.Created ? new PeopleResult(PeopleOutcome.Done, Body: new { cancelled, reissued = draft.Body }) : draft;
    }

    public async Task<PeopleResult> AcknowledgeAsync(Guid id, long? rowVersion, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(LetterPermissions.Acknowledge, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (rowVersion is not { } expected)
        {
            return PeopleResult.Invalid(PersonService.RowVersionRequired);
        }

        var row = await VisibleRowAsync(id, "read", true, cancellationToken).ConfigureAwait(false);
        if (row is null || !await access.IsOwnAsync(row.EmploymentId, cancellationToken).ConfigureAwait(false))
        {
            db.ChangeTracker.Clear();
            return PeopleResult.NotFound; // only the employee accepts their own letter
        }

        if (row.RowVersion != expected)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        if (row.Status != LetterStatuses.Issued)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(LetterErrors.WrongStatus);
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == row.EmploymentId, cancellationToken).ConfigureAwait(false);
        var types = await letterTypes.ByCodeAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        row.Status = LetterStatuses.Acknowledged;
        row.AcknowledgedAt = now;
        EmploymentApplier.Bump(row, now, actor.UserId);
        if (types.TryGetValue(row.LetterType, out var type))
        {
            var payload = Payload(row, employment, type, null);
            payload["requested_by_user_id"] = row.CreatedBy;
            applier.RaiseFor(LetterEvents.Acknowledged, "hrm.employee_letter", row.Id, now, actor.UserId, payload);
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: (await EntriesAsync([row], cancellationToken).ConfigureAwait(false))[0]);
    }

    // ------------------------------------------------------------------ letter types

    public async Task<PeopleResult> TypesAsync(CancellationToken cancellationToken)
    {
        var manage = await permissions.HasPermissionAsync(LetterPermissions.ManageTypes, cancellationToken).ConfigureAwait(false);
        var hr = manage || await access.IsHrAsync(cancellationToken).ConfigureAwait(false);
        if (!hr && !await permissions.HasPermissionAsync(LetterPermissions.Request, cancellationToken).ConfigureAwait(false) && !await permissions.HasPermissionAsync(LetterPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var detail = await ListDetailAsync(cancellationToken).ConfigureAwait(false);
        var salary = await access.HasSalaryRightAsync(cancellationToken).ConfigureAwait(false);
        var items = (detail?.Items ?? []).Select(i => LetterRules.TypeOf(i.Code, VaultLabel(i.Label), i.Attributes ?? default, i.IsActive, i.Id, i.RowVersion, merge.Fields)).ToList();
        if (!manage)
        {
            // HR without the salary right is not offered a letter that must state one, payroll none of HR's (R-3526); an employee's own certificate states their own (R-3304).
            var hrLetters = hr && await access.MakesHrLettersAsync(cancellationToken).ConfigureAwait(false);
            items = [.. items.Where(i => i.IsActive && (hr ? (salary || i.Salary != LetterSalaryRules.Required) && (hrLetters || i.Salary != LetterSalaryRules.None) : i.SelfService))];
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { items });
    }

    public async Task<PeopleResult> SaveTypeAsync(string? code, LetterTypeWrite request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(LetterPermissions.ManageTypes, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = LetterRules.CheckType(request, merge.Fields, code is null);
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var detail = await ListDetailAsync(cancellationToken).ConfigureAwait(false);
        if (detail is null)
        {
            return PeopleResult.NotFound;
        }

        try
        {
            if (code is null)
            {
                var attributes = LetterRules.AttributesOf(request.NeedsApproval ?? false, request.SelfService ?? false, request.Fields, request.EventKinds, request.Salary ?? LetterSalaryRules.None, request.NeedsText ?? false,
                    request.HandledBy ?? LetterHandlers.HrAndPayroll);
                if (HrOnlyWithSalary(request.HandledBy, request.Salary))
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["handledBy"] = [LetterErrors.HrOnlyNoSalary] });
                }

                await lists.AddItemAsync(detail.Id, new OptionItemCreate(request.Code!.Trim(), new Names(request.Label?.GetValueOrDefault("en"), request.Label?.GetValueOrDefault("ur")), request.IsActive, JsonSerializer.SerializeToElement(attributes)), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var item = detail.Items.FirstOrDefault(i => string.Equals(i.Code, code, StringComparison.OrdinalIgnoreCase));
                if (item is null)
                {
                    return PeopleResult.NotFound;
                }

                if (request.RowVersion is not { } expected)
                {
                    return PeopleResult.Invalid(PersonService.RowVersionRequired);
                }

                if (item.RowVersion != expected)
                {
                    return PeopleResult.Conflict(PersonService.Concurrency);
                }

                var current = LetterRules.TypeOf(item.Code, VaultLabel(item.Label), item.Attributes ?? default, item.IsActive, item.Id, item.RowVersion, merge.Fields);
                var needs = request.NeedsApproval ?? current.NeedsApproval;
                var attributes = LetterRules.AttributesOf(needs, request.SelfService ?? current.SelfService, request.Fields ?? current.Fields, request.EventKinds ?? current.EventKinds,
                    request.Salary ?? current.Salary, request.NeedsText ?? current.NeedsText, request.HandledBy ?? current.HandledBy);
                if (HrOnlyWithSalary(request.HandledBy ?? current.HandledBy, request.Salary ?? current.Salary))
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { [request.HandledBy is null ? "salary" : "handledBy"] = [LetterErrors.HrOnlyNoSalary] });
                }

                var label = new Names(request.Label?.GetValueOrDefault("en") ?? item.Label.En, request.Label?.GetValueOrDefault("ur") ?? item.Label.Ur);
                await lists.EditItemAsync(detail.Id, item.Id, new OptionItemEdit(label, request.IsActive ?? item.IsActive, expected, JsonSerializer.SerializeToElement(attributes)), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (MetadataRefusedException ex)
        {
            return ex.Status == 409 ? PeopleResult.Conflict(ex.ErrorKey) : ex.Field is { } field
                ? PeopleResult.Fields(new Dictionary<string, string[]> { [field] = [ex.ErrorKey] })
                : PeopleResult.Invalid(ex.ErrorKey);
        }

        var types = await TypesAsync(cancellationToken).ConfigureAwait(false);
        return code is null ? new PeopleResult(PeopleOutcome.Created, Body: types.Body) : types;
    }

    private static bool HrOnlyWithSalary(string? handledBy, string? salary) => handledBy == LetterHandlers.Hr && salary is not (null or LetterSalaryRules.None);

    private async Task<OptionListDetail?> ListDetailAsync(CancellationToken ct)
    {
        var list = (await lists.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(l => string.Equals(l.Code, LetterEvents.TypeList, StringComparison.OrdinalIgnoreCase));
        return list is null ? null : await lists.GetAsync(list.Id, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ the maker's own words, and what a letter needs before it goes on

    public async Task<PeopleResult> ChangeTextAsync(Guid id, LetterTextEdit request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(LetterPermissions.Update, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (request.RowVersion is not { } expected)
        {
            return PeopleResult.Invalid(PersonService.RowVersionRequired);
        }

        var row = await VisibleRowAsync(id, "update", true, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        var words = LetterRules.CleanText(request.Text);
        var refused = row.RowVersion != expected ? PeopleResult.Conflict(PersonService.Concurrency)
            : row.Status != LetterStatuses.Draft ? PeopleResult.Conflict(LetterErrors.WrongStatus) // what was approved or issued stays as it is
            : words is null ? null
            : await TextProblemAsync(words, row.TemplateId, cancellationToken).ConfigureAwait(false);
        if (refused is not null)
        {
            db.ChangeTracker.Clear();
            return refused;
        }

        var data = JsonNode.Parse(row.Data.RootElement.GetRawText())!.AsObject();
        var letter = data["letter"] as JsonObject ?? [];
        data["letter"] = null;
        letter["text"] = words;
        data["letter"] = letter;
        row.Data = JsonSerializer.SerializeToDocument(data);
        EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: (await EntriesAsync([row], cancellationToken).ConfigureAwait(false))[0]);
    }

    /// <summary>The maker's own words of a letter, as typed.</summary>
    internal static string? TextOf(EmployeeLetter row) =>
        row.Data.RootElement is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty("letter", out var letter) && letter.ValueKind == JsonValueKind.Object
        && letter.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;

    /// <summary>Why the words cannot be taken: too long, or the template in force would not print them (they are never dropped in silence).</summary>
    private async Task<PeopleResult?> TextProblemAsync(string words, Guid templateId, CancellationToken ct)
    {
        var problem = words.Length > LetterRules.MostText ? LetterErrors.TextTooLong
            : (await PrintedAsync(templateId, ct).ConfigureAwait(false))?.Contains(LetterRules.TextField) == true ? null : LetterErrors.TextNotPrinted;
        return problem is null ? null : PeopleResult.Fields(new Dictionary<string, string[]> { ["text"] = [problem] });
    }

    /// <summary>The fields the text in force prints; null when there is none, or it may not be read.</summary>
    private async Task<IReadOnlyList<string>?> PrintedAsync(Guid templateId, CancellationToken ct)
    {
        try
        {
            return await templates.UsedFieldsAsync(templateId, ct).ConfigureAwait(false);
        }
        catch (TemplateDocumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// What stops a letter from being sent for approval or issued: a warning without a word about what happened (R-3306), a certificate without the salary (R-3301) or whose text does not print it (R-3522), a salary that is no longer what the letter prints (R-3305).
    /// </summary>
    private async Task<PeopleResult?> UnfinishedAsync(EmployeeLetter row, LetterTypeView type, Employment employment, CancellationToken ct)
    {
        if (!row.ContainsSalary && !type.NeedsText && type.Salary != LetterSalaryRules.Required)
        {
            return null;
        }

        if (await PrintedAsync(row.TemplateId, ct).ConfigureAwait(false) is not { } printed)
        {
            return PeopleResult.Conflict(LetterErrors.NoTemplate);
        }

        if (LetterRules.MustPrintSalary(type, merge.Fields) && !LetterRules.PrintsSalary(printed, merge.Fields))
        {
            return PeopleResult.Conflict(LetterErrors.SalaryNotPrinted);
        }

        if (type.Salary == LetterSalaryRules.Required && !row.ContainsSalary)
        {
            return PeopleResult.Conflict(LetterErrors.NoSalary);
        }

        if (type.NeedsText && TextOf(row) is null && printed.Contains(LetterRules.TextField))
        {
            return PeopleResult.Conflict(LetterErrors.TextRequired);
        }

        var salary = row.ContainsSalary ? LetterRules.SalaryPrinted(printed).ToList() : [];
        if (salary.Count == 0)
        {
            return null;
        }

        var today = await applier.TodayAsync(employment.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var now = await merge.ValuesAsync(employment, salary, row.Language ?? LetterRules.English, today, row.SourceType == "employment_event" ? row.SourceId : null, ct, LetterRules.TellsComingRaise(type.Code, type.EventKinds)).ConfigureAwait(false);
        using var fresh = JsonSerializer.SerializeToDocument(LetterRules.Nest(now));
        static JsonElement? At(JsonElement root, string key) =>
            root.TryGetProperty("salary", out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;
        var same = salary.Select(p => p[SalaryLetterCatalog.Prefix.Length..].Split("[]")[0]).Distinct(StringComparer.Ordinal).All(key =>
            (At(fresh.RootElement, key), At(row.Data.RootElement, key)) switch
            {
                (null, null) => true,
                ({ } a, { } b) => JsonElement.DeepEquals(a, b),
                _ => false,
            });
        return same ? null : PeopleResult.Conflict(LetterErrors.SalaryChanged);
    }

    // ------------------------------------------------------------------ helpers

    private async Task<EmployeeLetter?> VisibleRowAsync(Guid id, string action, bool tracked, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(LetterPermissions.Read, ct).ConfigureAwait(false))
        {
            return null;
        }

        var query = db.Set<EmployeeLetter>().Where(l => l.Id == id);
        var row = await (tracked ? query : query.AsNoTracking()).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (row is null || !await access.InScopeAsync(row, "read", ct).ConfigureAwait(false) || !await access.VisibleAsync(row, ct).ConfigureAwait(false))
        {
            return null;
        }

        return action == "read" || await access.InScopeAsync(row, action, ct).ConfigureAwait(false) ? row : null;
    }

    /// <summary>The letter to cancel: one the caller may see and change, or a draft they may only cancel (R-3521).</summary>
    private async Task<(EmployeeLetter? Row, bool OnlyCancel)> CancellableRowAsync(Guid id, CancellationToken ct)
    {
        if (await VisibleRowAsync(id, "update", true, ct).ConfigureAwait(false) is { } visible)
        {
            return (visible, false);
        }

        db.ChangeTracker.Clear();
        var row = await db.Set<EmployeeLetter>().FirstOrDefaultAsync(l => l.Id == id, ct).ConfigureAwait(false);
        var may = row is not null && await access.InScopeAsync(row, "read", ct).ConfigureAwait(false) && await access.InScopeAsync(row, "update", ct).ConfigureAwait(false)
            && (await access.OnlyCancelledAsync([row], [], ct).ConfigureAwait(false)).Count == 1;
        return may ? (row, true) : (null, false);
    }

    private async Task<(Employment? Employment, PeopleResult? Failure)> EmploymentAsync(Guid? employmentId, string action, CancellationToken ct)
    {
        Employment? employment;
        if (employmentId is { } id && id != Guid.Empty)
        {
            employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct).ConfigureAwait(false);
        }
        else
        {
            var user = actor.UserId;
            var own = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == user && CurrentStatuses.Contains(e.Status)).OrderBy(e => e.EmployeeNo).Take(2).ToListAsync(ct).ConfigureAwait(false);
            if (own.Count != 1)
            {
                return (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentId"] = [LetterErrors.EmploymentClosed] }));
            }

            employment = own[0];
        }

        if (employment is null)
        {
            return (null, PeopleResult.NotFound);
        }

        if (employmentId is not null && employmentId != Guid.Empty)
        {
            var probe = new EmployeeLetter { CompanyId = employment.CompanyId, EmploymentId = employment.Id };
            if (!await access.InScopeAsync(probe, action, ct).ConfigureAwait(false))
            {
                return (null, PeopleResult.NotFound);
            }
        }

        return (employment, null);
    }

    private async Task<(LetterTypeView? Type, PeopleResult? Failure)> ActiveTypeAsync(string? code, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["letterType"] = [LetterErrors.TypeRequired] }));
        }

        var types = await letterTypes.ByCodeAsync(ct).ConfigureAwait(false);
        return types.TryGetValue(code.Trim(), out var type) && type.IsActive
            ? (type, null)
            : (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["letterType"] = [LetterErrors.TypeUnknown] }));
    }

    internal static Dictionary<string, string> VaultLabel(Names names)
    {
        var label = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(names.En))
        {
            label["en"] = names.En;
        }

        if (!string.IsNullOrEmpty(names.Ur))
        {
            label["ur"] = names.Ur;
        }

        return label;
    }

    private async Task<bool> EmailOnAsync(Guid companyId, CancellationToken ct)
    {
        var value = (await settings.GetAsync(LetterEvents.EmailSetting, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind != JsonValueKind.False;
    }

    private static PeopleResult Refused(TemplateDocumentException ex) =>
        ex.Status == 403 ? PeopleResult.Forbidden() : ex.Status == 404 ? PeopleResult.NotFound : ex.Status == 409 ? PeopleResult.Conflict(ex.ErrorKey) : PeopleResult.Invalid(ex.ErrorKey);

    private static Dictionary<string, object?> Payload(EmployeeLetter row, Employment employment, LetterTypeView type, Guid? userToTell) => new(StringComparer.Ordinal)
    {
        ["letter_id"] = row.Id,
        ["employment_id"] = employment.Id,
        ["company_id"] = row.CompanyId,
        ["employee_no"] = employment.EmployeeNo,
        ["employee_user_id"] = userToTell,
        ["letter_type"] = type.Label.TryGetValue("en", out var en) ? en : type.Code,
        ["letter_no"] = LetterRules.IsPlaceholder(row.LetterNo) ? string.Empty : row.LetterNo,
        ["link"] = row.Status is LetterStatuses.Issued or LetterStatuses.Cancelled ? $"/me/letters?letter={row.Id}" : $"/people/letters?letter={row.Id}",
    };

    private async Task<IReadOnlyList<LetterEntry>> EntriesAsync(IReadOnlyList<EmployeeLetter> rows, CancellationToken ct)
    {
        var types = await letterTypes.ByCodeAsync(ct).ConfigureAwait(false);
        var employmentIds = rows.Select(r => r.EmploymentId).Distinct().ToList();
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => employmentIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct).ConfigureAwait(false);
        var personIds = employments.Values.Select(e => e.PersonId).Distinct().ToList();
        var persons = await db.Set<Person>().AsNoTracking().Where(p => personIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct).ConfigureAwait(false);
        var ids = rows.Select(r => r.Id).ToList();
        return [.. rows.Select(r =>
        {
            var employment = employments[r.EmploymentId];
            var name = persons.TryGetValue(employment.PersonId, out var p) ? string.Join(' ', new[] { p.FirstName, p.LastName }.Where(s => !string.IsNullOrWhiteSpace(s))) : null;
            types.TryGetValue(r.LetterType, out var type);
            return new LetterEntry(r.Id, r.EmploymentId, employment.EmployeeNo, name, r.LetterType, type?.Label ?? new Dictionary<string, string> { ["en"] = r.LetterType },
                LetterRules.IsPlaceholder(r.LetterNo) ? null : r.LetterNo, r.Status, r.Language, r.ContainsSalary, type?.NeedsApproval ?? false, r.IssuedAt, r.EmailedAt, r.AcknowledgedAt,
                r.CancelledAt, r.CancelReason, r.ReplacesLetterId, null, r.WorkflowInstanceId, r.SourceType, r.SourceId, r.CreatedAt, r.RowVersion);
        })];
    }
}
