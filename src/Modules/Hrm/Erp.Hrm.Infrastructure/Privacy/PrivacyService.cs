using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Privacy;
using Erp.Hrm.Contracts.Privacy;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Audit;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Numbering;
using Erp.Kernel.Contracts.Privacy;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Privacy;

/// <summary>
/// The privacy tools (slice S1.53a Build items 1 to 3; GHR-05, FR-HRM-PRV-10, FR-XM-32). HR registers a person's request inside its data scope on
/// <c>hrm.privacy_requests</c> (never about themselves); an access request goes to the approval route <c>hrm.privacy_request</c>, an erasure to
/// <c>hrm.erasure_approval</c> with the plan worked out at registration (a request nothing of which may be erased now is refused with the plan, so the reason is
/// seen at once). The kernel never lets the requester or the person decide. An approved request is completed by a holder of the manage permission (or by the
/// nightly job <c>hrm.retention_purge</c> for erasures): the copy of an access request is made and put in the vault with its expiry; an erasure is worked out again
/// and applied as far as it is still allowed (a hold or a new employment since stops it), and what was done and refused is kept on the request.
/// Correction (Build item 2) is the self-service change request route (S1.26a), whose request keeps the value it replaced (<c>current_snapshot</c>).
/// </summary>
internal sealed class PrivacyService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ICallerAccess caller,
    EmploymentApplier applier,
    IWorkflowService workflow,
    INumberAllocator numbers,
    ISettings settings,
    PrivacyPlanner planner,
    PrivacyExporter exporter,
    IPersonalFiles files,
    IAuditEvents audit) : IPrivacyService
{
    public const string NumberType = "hrm.privacy_request_no";
    public const string KindInvalid = "errors.hrm.privacy.kind_invalid";
    public const string PersonRequired = "errors.hrm.privacy.person_required";
    public const string NoEmployment = "errors.hrm.privacy.no_employment";
    public const string NoUser = "errors.hrm.privacy.no_user";
    public const string ScopeIncomplete = "errors.hrm.privacy.scope_incomplete";
    public const string InProgress = "errors.hrm.privacy.in_progress";

    private static readonly string[] Waiting = [PrivacyRules.Submitted, PrivacyRules.Approved];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> CategoriesAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(PrivacyPermissions.Manage, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        // S1.93 (R-2856): how long a company keeps its data is told to those who answer privacy requests for that company; any other company is not found, like one that is not there.
        if (companyId is { } asked && !await caller.CoversCompanyAsync(PrivacyPermissions.Manage, asked, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var periods = companyId is { } company ? await planner.PeriodsAsync(company, ct).ConfigureAwait(false) : new Dictionary<string, PrivacyRules.Period>();
        return new PeopleResult(PeopleOutcome.Done, Body: planner.Sources.SelectMany(s => s.Categories.Select(c =>
        {
            var (months, warnings) = PrivacyRules.PeriodOf(c.RetentionOf, periods);
            return new
            {
                module = s.ModuleCode, code = c.Code, action = c.Action, keepReason = c.KeepReason, retentionOf = c.RetentionOf, attributesIdentity = c.AttributesIdentity,
                tables = c.Tables, retentionMonths = months, warnings,
            };
        })).ToList());
    }

    public async Task<PeopleResult> PreviewAsync(PrivacyPreviewInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        var (subject, failure) = await SubjectInScopeAsync(input.PersonId, ct).ConfigureAwait(false);
        if (subject is null)
        {
            return failure!;
        }

        var asked = input.Categories ?? [];
        if (Unknown(asked) is { } bad)
        {
            return bad;
        }

        var company = subject.Latest!.CompanyId;
        var today = await applier.TodayAsync(company, clock.UtcNow, ct).ConfigureAwait(false);
        var plan = await planner.PlanAsync(subject, asked, company, today, ct).ConfigureAwait(false);
        // S1.89b (R-2714): what would refuse a request or its completion later, said before anything is asked: a request already on its way, and a person without a user, for whom no copy can be made.
        var waiting = await db.Set<PrivacyRequest>().AsNoTracking().Where(r => r.PersonId == subject.Person.Id && Waiting.Contains(r.Status)).OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.Kind, r.RequestNo, r.Status }).ToListAsync(ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            personId = subject.Person.Id, today, items = plan, personNo = subject.Person.PersonNo, companyId = company, employments = subject.Employments.Count, hasUser = subject.Subject.UserIds.Count > 0, waiting,
            withIdentity = planner.Categories.Where(c => c.RetentionOf == PrivacyRules.Identity && c.Code != PrivacyRules.Identity).Select(c => c.Code).ToList(),
        });
    }

    public async Task<PeopleResult> CreateAsync(PrivacyRequestInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        var kind = input.Kind?.Trim();
        if (kind is not (PrivacyRules.KindAccess or PrivacyRules.KindErasure))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["kind"] = [KindInvalid] });
        }

        var reason = string.IsNullOrWhiteSpace(input.Reason) ? null : input.Reason.Trim();
        if (reason is null || reason.Length > 1000)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [reason is null ? PrivacyRules.ReasonRequired : PrivacyRules.TextTooLong] });
        }

        var asked = (input.Categories ?? []).Select(c => c.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (Unknown(asked) is { } bad)
        {
            return bad;
        }

        var (subject, failure) = await SubjectInScopeAsync(input.PersonId, ct).ConfigureAwait(false);
        if (subject is null)
        {
            return failure!;
        }

        return await CreateForAsync(subject, kind, reason, asked, input.ReceivedOn, input.Language, ct).ConfigureAwait(false);
    }

    public async Task<PeopleResult> CreateOwnAsync(OwnDataExportInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(PrivacyPermissions.RequestOwn, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var reason = string.IsNullOrWhiteSpace(input.Reason) ? null : input.Reason.Trim();
        if (reason is null || reason.Length > 1000)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [reason is null ? PrivacyRules.ReasonRequired : PrivacyRules.TextTooLong] });
        }

        // The person is the signed-in user's own (never a request input): the person of their newest employment that names them.
        var mine = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId).OrderByDescending(e => e.JoiningDate).ThenByDescending(e => e.Id).Select(e => e.PersonId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var subject = mine == Guid.Empty ? null : await planner.SubjectAsync(mine, actor.UserId, ct).ConfigureAwait(false);
        if (subject is null)
        {
            return PeopleResult.NotFound;
        }

        if (subject.Latest is null)
        {
            return PeopleResult.Conflict(NoEmployment);
        }

        return await CreateForAsync(subject, PrivacyRules.KindAccess, reason, [], null, input.Language, ct).ConfigureAwait(false);
    }

    public async Task<PeopleResult> OwnRequestsAsync(CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(PrivacyPermissions.RequestOwn, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        // The signed-in user's own persons, from the employments that name them; never a request input. An erasure is not listed: this is the page of the person's copies.
        var mine = db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId).Select(e => (Guid?)e.PersonId);
        var rows = await db.Set<PrivacyRequest>().AsNoTracking().Where(r => r.Kind == PrivacyRules.KindAccess && mine.Contains(r.PersonId)).OrderByDescending(r => r.Id).Take(50).ToListAsync(ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = rows.Select(r => new { r.Id, r.RequestNo, r.ReceivedOn, r.Status, r.CompletedAt, r.ExpiresOn, files = CopyFiles(r) }) });
    }

    /// <summary>The two files of a copy that is still there: the summary to print and the data file (the order <see cref="ExportAsync"/> writes them in).</summary>
    private static List<object> CopyFiles(PrivacyRequest row)
    {
        if (row.Status != PrivacyRules.Completed || row.Outcome is null || !row.Outcome.RootElement.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return [.. files.EnumerateArray().Zip(["summary", "data"], (f, kind) => (object)new { id = f.GetGuid(), kind })];
    }

    private async Task<PeopleResult> CreateForAsync(PrivacySubject subject, string kind, string reason, List<string> asked, DateOnly? receivedOn, string? language, CancellationToken ct)
    {
        var latest = subject.Latest!;
        var now = clock.UtcNow;
        var today = await applier.TodayAsync(latest.CompanyId, now, ct).ConfigureAwait(false);
        var received = receivedOn ?? today;
        if (received > today)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["receivedOn"] = [PrivacyRules.ReceivedInFuture] });
        }

        Task<bool> WaitsAsync() => db.Set<PrivacyRequest>().AsNoTracking().AnyAsync(r => r.PersonId == subject.Person.Id && r.Kind == kind && Waiting.Contains(r.Status), ct);
        if (await WaitsAsync().ConfigureAwait(false))
        {
            return PeopleResult.Conflict(PrivacyRules.Pending);
        }

        JsonObject plan;
        if (kind == PrivacyRules.KindErasure)
        {
            var items = await planner.PlanAsync(subject, asked, latest.CompanyId, today, ct).ConfigureAwait(false);
            if (PrivacyRules.AllowedCategories(items).Count == 0)
            {
                return PeopleResult.Conflict(PrivacyRules.NothingAllowed, new Dictionary<string, object?> { ["plan"] = items });
            }

            plan = PlanJson(subject, items, null);
        }
        else
        {
            var states = await planner.StatesAsync(subject, ct).ConfigureAwait(false);
            plan = PlanJson(subject, null, states.Where(s => s.Records > 0 && !s.Category.Confidential).ToList());
            if (language is "ur" or "en")
            {
                plan["language"] = language;
            }
        }

        try
        {
            var strategy = db.Database.CreateExecutionStrategy();
            PeopleResult result = PeopleResult.NotFound;
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                var transaction = tx.GetDbTransaction();

                // One waiting request of a kind per person, also when several are sent at the same moment (S1.93, R-2848): each waits for the one before and then sees it.
                var one = $"hrm.privacy_request:{subject.Person.Id:N}:{kind}";
                await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({one}, 0))", ct).ConfigureAwait(false);
                if (await WaitsAsync().ConfigureAwait(false))
                {
                    result = PeopleResult.Conflict(PrivacyRules.Pending);
                    return;
                }

                var row = new PrivacyRequest
                {
                    Id = Guid.CreateVersion7(now), CompanyId = latest.CompanyId, Kind = kind, PersonId = subject.Person.Id, EmploymentId = latest.Id, ReceivedOn = received,
                    Reason = reason, Categories = [.. asked], Plan = JsonDocument.Parse(plan.ToJsonString()), Status = PrivacyRules.Submitted,
                    CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
                };
                row.RequestNo = await numbers.AssignAsync(new NumberRequest(NumberType, row.CompanyId, null, received), transaction, ct).ConfigureAwait(false);
                db.Add(row);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["company"] = JsonSerializer.SerializeToElement(row.CompanyId.ToString()),
                    ["employment"] = JsonSerializer.SerializeToElement(latest.Id.ToString()),
                    ["employee_no"] = JsonSerializer.SerializeToElement(latest.EmployeeNo),
                    ["request_no"] = JsonSerializer.SerializeToElement(row.RequestNo),
                    ["kind"] = JsonSerializer.SerializeToElement(kind),
                    ["reason"] = JsonSerializer.SerializeToElement(reason),
                };
                if (latest.UserRef is { } employee)
                {
                    values["employee"] = JsonSerializer.SerializeToElement(employee.ToString());
                }

                var flow = kind == PrivacyRules.KindAccess ? PrivacyFlows.Access : PrivacyFlows.Erasure;
                var started = await workflow.StartAsync(new WorkflowStartRequest(flow, row.Id, row.CompanyId, subject.Subject.UserIds, values), transaction, ct).ConfigureAwait(false);
                row.WorkflowInstanceId = started.InstanceId;
                EmploymentApplier.Bump(row, now, actor.UserId);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                result = new PeopleResult(PeopleOutcome.Created, Body: new { id = row.Id, requestNo = row.RequestNo, status = row.Status, instanceId = started.InstanceId, rowVersion = row.RowVersion, plan });
            }).ConfigureAwait(false);
            return result;
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }
    }

    public async Task<PeopleResult> CompleteAsync(Guid id, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(PrivacyPermissions.Manage, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<PrivacyRequest>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, PrivacyRequestAccess.Scope, "manage", Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (row.PersonId is { } person && (await planner.SubjectAsync(person, actor.UserId, ct).ConfigureAwait(false))?.Subject.UserIds.Contains(actor.UserId) == true)
        {
            return PeopleResult.Forbidden(PrivacyRules.OwnRequest);
        }

        if (row.Status != PrivacyRules.Approved)
        {
            return PeopleResult.Conflict(PrivacyRules.NotApproved);
        }

        await using var held = await PrivacyCompletion.LockAsync(db, row.Id, ct).ConfigureAwait(false);
        if (held is null)
        {
            return PeopleResult.Conflict(InProgress); // the job or another person is completing it now (review S1.53a finding 6)
        }

        try
        {
            var body = row.Kind == PrivacyRules.KindAccess
                ? await ExportAsync(row, ct).ConfigureAwait(false)
                : await new PrivacyCompletion(db, clock, planner, applier, audit).ApplyAsync(row.Id, actor.UserId, ct).ConfigureAwait(false);
            return body is PeopleResult refused ? refused : body is null ? PeopleResult.Conflict(PrivacyRules.NotApproved) : new PeopleResult(PeopleOutcome.Done, Body: body);
        }
        catch (AttachmentUploadException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }
    }

    /// <summary>
    /// Makes the copy of an approved access request: a vault entry of type <c>privacy_export</c> on the subject's newest employment, committed first as requested (the
    /// file mechanism checks the entry's access, and a vault entry takes files only while requested), the two files on it, then the entry verified and the request
    /// completed with the entry and its expiry (setting <c>hrm.privacy.export_days</c>).
    /// </summary>
    private async Task<object?> ExportAsync(PrivacyRequest request, CancellationToken ct)
    {
        var subject = await planner.SubjectAsync(request.PersonId!.Value, actor.UserId, ct).ConfigureAwait(false);
        if (subject?.Latest is not { } latest)
        {
            return null;
        }

        if (subject.Subject.UserIds.Count == 0)
        {
            return PeopleResult.Conflict(NoUser); // the copy is the person's own (finding 1): without a user nobody could read it
        }

        var now = clock.UtcNow;
        var today = await applier.TodayAsync(latest.CompanyId, now, ct).ConfigureAwait(false);
        var days = (await settings.GetAsync("hrm.privacy.export_days", new SettingContext(latest.CompanyId, null), ct).ConfigureAwait(false)).Value;
        var expiresOn = today.AddDays(days.ValueKind == JsonValueKind.Number && days.TryGetInt32(out var d) && d > 0 ? d : 30);
        var language = request.Plan.RootElement.TryGetProperty("language", out var l) && l.GetString() == "ur" ? "ur" : "en";
        var entry = new EmployeeDocument
        {
            Id = Guid.CreateVersion7(now), CompanyId = latest.CompanyId, EmploymentId = latest.Id, DocumentType = PrivacyFlows.ExportDocumentType,
            Title = request.RequestNo, IssueDate = today, ExpiryDate = expiresOn, Status = "requested", // takes its files only while requested (S1.24a review M1); verified below
            CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
        };
        db.ChangeTracker.Clear();
        db.Add(entry);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        (Guid Pdf, Guid Json, int Tables, int Rows) stored;
        try
        {
            stored = await exporter.StoreAsync(planner, planner.Sources.OfType<HrmPersonalData>().FirstOrDefault(), request, subject, entry.Id, language, now, expiresOn, ct).ConfigureAwait(false);
        }
        catch
        {
            // Nothing of a failed copy stays (review S1.53a finding 10): files already stored are destroyed, the entry removed.
            var left = await files.ListAsync([entry.Id, request.Id], [], CancellationToken.None).ConfigureAwait(false);
            await files.DestroyAsync([.. left.Select(f => f.Id)], request.RequestNo + ": copy not completed", actor.UserId, CancellationToken.None).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            var failed = await db.Set<EmployeeDocument>().FirstAsync(e => e.Id == entry.Id, ct).ConfigureAwait(false);
            failed.Status = "removed";
            EmploymentApplier.Bump(failed, clock.UtcNow, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            throw;
        }

        db.ChangeTracker.Clear();
        var vault = await db.Set<EmployeeDocument>().FirstAsync(e => e.Id == entry.Id, ct).ConfigureAwait(false);
        vault.FileId = stored.Pdf;
        vault.Status = "verified";
        vault.SubmittedAt = now;
        vault.VerifiedAt = now;
        vault.VerifiedBy = actor.UserId;
        EmploymentApplier.Bump(vault, now, actor.UserId);
        var row = await db.Set<PrivacyRequest>().FirstAsync(r => r.Id == request.Id, ct).ConfigureAwait(false);
        if (row.Status != PrivacyRules.Approved || row.RowVersion != request.RowVersion)
        {
            throw new DbUpdateConcurrencyException("The privacy request changed while its copy was made.");
        }

        var outcome = new JsonObject { ["documentId"] = entry.Id, ["files"] = new JsonArray(stored.Pdf, stored.Json), ["tables"] = stored.Tables, ["rows"] = stored.Rows };
        row.Status = PrivacyRules.Completed;
        row.DocumentId = entry.Id;
        row.ExpiresOn = expiresOn;
        row.CompletedAt = now;
        row.Outcome = JsonDocument.Parse(outcome.ToJsonString());
        EmploymentApplier.Bump(row, now, actor.UserId);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new { id = row.Id, status = row.Status, documentId = entry.Id, expiresOn, files = new[] { stored.Pdf, stored.Json }, tables = stored.Tables, rows = stored.Rows };
    }

    /// <summary>The subject of a request, in the caller's data scope for the manage action on the person's newest employment, and never the caller (FR-XM-32).</summary>
    private async Task<(PrivacySubject? Subject, PeopleResult? Failure)> SubjectInScopeAsync(Guid? personId, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(PrivacyPermissions.Manage, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        if (personId is not { } id)
        {
            return (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["personId"] = [PersonRequired] }));
        }

        var subject = await planner.SubjectAsync(id, actor.UserId, ct).ConfigureAwait(false);
        if (subject is null)
        {
            return (null, PeopleResult.NotFound);
        }

        if (subject.Latest is not { } latest)
        {
            return (null, PeopleResult.Conflict(NoEmployment));
        }

        var probe = new PrivacyRequest { CompanyId = latest.CompanyId, EmploymentId = latest.Id, PersonId = id };
        if (!await scope.AllowsAsync(probe, PrivacyRequestAccess.Scope, "manage", Source, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound);
        }

        // A request covers every employment of the person, in every company (review S1.53a finding 1): the caller's scope must cover them all.
        foreach (var other in subject.Employments.Where(e => e.Id != latest.Id))
        {
            if (!await scope.AllowsAsync(new PrivacyRequest { CompanyId = other.CompanyId, EmploymentId = other.Id, PersonId = id }, PrivacyRequestAccess.Scope, "manage", Source, ct).ConfigureAwait(false))
            {
                return (null, PeopleResult.Forbidden(ScopeIncomplete));
            }
        }

        return subject.Subject.UserIds.Contains(actor.UserId) ? (null, PeopleResult.Forbidden(PrivacyRules.OwnRequest)) : (subject, null);
    }

    private PeopleResult? Unknown(IReadOnlyCollection<string> asked)
    {
        var known = planner.Categories.Select(c => c.Code).ToHashSet(StringComparer.Ordinal);
        return asked.Any(c => !known.Contains(c)) ? PeopleResult.Fields(new Dictionary<string, string[]> { ["categories"] = [PrivacyRules.UnknownCategory] }) : null;
    }

    /// <summary>The stored plan: one subject with the erasure's items or the access request's holdings.</summary>
    internal static JsonObject PlanJson(PrivacySubject subject, IReadOnlyList<PrivacyRules.PlanItem>? items, IReadOnlyList<PrivacyRules.CategoryState>? holdings)
    {
        var one = new JsonObject { ["personId"] = subject.Person.Id, ["personNo"] = subject.Person.PersonNo };
        if (items is not null)
        {
            one["items"] = JsonSerializer.SerializeToNode(items, JsonSerializerOptions.Web);
        }

        if (holdings is not null)
        {
            one["holdings"] = new JsonArray([.. holdings.Select(h => (JsonNode)new JsonObject { ["category"] = h.Category.Code, ["records"] = h.Records })]);
        }

        var plan = new JsonObject { ["subjects"] = new JsonArray(one) };
        PrivacyPlanText.Neutral(plan);
        return plan;
    }

    internal static string Day(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
