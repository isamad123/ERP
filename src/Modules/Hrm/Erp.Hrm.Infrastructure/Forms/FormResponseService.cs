using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Forms;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Checklists;
using Erp.Hrm.Contracts.Forms;
using Erp.Hrm.Contracts.Separations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Checklists;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Leave;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Forms;

/// <summary>
/// Responses to a form version (slice S1.48 Build items 3 and 4; FR-HRM-PRF-03, FR-HRM-ONB-12, GHR-02, GHR-06, FR-XM-32). One response is one respondent's answers about one employee in one
/// context. A caller sees and answers only the sections their role holds (<see cref="FormRoles"/>): the employee being reviewed, the manager, HR (everyone who may design forms). A response is a
/// draft until submitted (mandatory, type and range checks), then waits for sign-off by the subject's line manager (the field <c>line_manager</c>, so a subject without a sign-in still reaches their
/// own manager, R-305) and is locked on approval; a database trigger refuses any change after that. The same service is the public contract <see cref="IFormResponseService"/>.
/// A leaver's exit form (context <c>exit</c>, slice S1.71c, FR-HRM-ONB-05, R-1742) is confidential: only the leaver writes it, it has no sign-off, once sent the leaver sees only that it was
/// sent, the answers are read (and the read is logged) only with <c>hrm.separations.exit_data</c> in scope and never by the leaver, and to everybody else the response does not exist.
/// </summary>
internal sealed class FormResponseService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    IWorkflowService workflow,
    ISensitiveAccessLog accessLog,
    EmploymentApplier applier) : IFormResponses, IFormResponseService
{
    public const string FormRequired = "errors.hrm.form.response.form_required";
    public const string FormUnknown = "errors.hrm.form.response.form_unknown";
    public const string NotPublished = "errors.hrm.form.response.not_published";
    public const string ContextInvalid = "errors.hrm.form.response.context_invalid";
    public const string RespondentRequired = "errors.hrm.form.response.respondent_required";
    public const string SubjectUnknown = "errors.hrm.form.response.subject_unknown";
    public const string AlreadyStarted = "errors.hrm.form.response.already_started";
    public const string NotDraft = "errors.hrm.form.response.not_draft";
    public const string NotSubmitted = "errors.hrm.form.response.not_submitted";
    public const string NotYours = "errors.hrm.form.response.not_yours";
    public const string SchemaBroken = "errors.hrm.form.response.schema_broken";
    public const string WithProposal = "errors.hrm.form.response.with_proposal";
    public const string ProbationElsewhere = "errors.hrm.form.response.probation_elsewhere";
    public const string ReviewAnswerElsewhere = "errors.hrm.performance.review_answer_elsewhere";

    private static readonly string[] Contexts = [FormValues.ContextReview, FormValues.ContextProbation, FormValues.ContextOnboarding, FormValues.ContextExit];

    private DbContextScopeSource Source => new(db);

    // ------------------------------------------------------------------ contract (IFormResponseService)

    async Task<FormResponseResult> IFormResponseService.StartAsync(FormResponseStartRequest request, CancellationToken cancellationToken)
    {
        var (result, id) = await StartCoreAsync(request, cancellationToken).ConfigureAwait(false);
        return Wrap(result, id);
    }

    async Task<FormResponseResult> IFormResponseService.SubmitAsync(Guid responseId, bool startSignOff, CancellationToken cancellationToken) =>
        Wrap(await SubmitAsync(responseId, startSignOff, cancellationToken).ConfigureAwait(false), responseId);

    async Task<FormResponseResult> IFormResponseService.LockAsync(Guid responseId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(FormPermissions.Design, cancellationToken).ConfigureAwait(false))
        {
            return FormResponseResult.Refused("errors.access.forbidden");
        }

        var row = await db.Set<FormResponse>().FirstOrDefaultAsync(r => r.Id == responseId, cancellationToken).ConfigureAwait(false);
        if (row is null || row.ContextType == FormValues.ContextExit || !await DesignsAsync(row, cancellationToken).ConfigureAwait(false) || !await scope.AllowsAsync(row, FormResponseAccess.Scope, "respond", Source, cancellationToken).ConfigureAwait(false) || await IsReviewAnswerAsync(row, cancellationToken).ConfigureAwait(false))
        {
            db.ChangeTracker.Clear();
            return FormResponseResult.Refused("errors.data.not_found");
        }

        if (await ProbationForms.ReviewOfAsync(db, row, cancellationToken).ConfigureAwait(false) is not null)
        {
            db.ChangeTracker.Clear();
            return FormResponseResult.Refused(WithProposal); // signed by the approval of the proposal only (G30)
        }

        if (row.Status != "submitted")
        {
            db.ChangeTracker.Clear();
            return FormResponseResult.Refused(NotSubmitted);
        }

        row.Status = "locked";
        EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
        var saved = await SaveAsync(row, cancellationToken).ConfigureAwait(false);
        return Wrap(saved, row.Id);
    }

    async Task<FormResponseSummary?> IFormResponseService.ReadSummaryAsync(Guid responseId, CancellationToken cancellationToken)
    {
        var (row, _, roles, _) = await ReadableAsync(responseId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        var (schema, _) = await SchemaOfAsync(row.FormVersionId, cancellationToken).ConfigureAwait(false);
        var answers = schema is null ? JsonSerializer.SerializeToElement(new Dictionary<string, object?>()) : FormRules.ReduceAnswers(schema, roles, row.Answers.RootElement);
        var canSeeScore = row.ContextType != FormValues.ContextExit && (await ScoresShownAsync([row], cancellationToken).ConfigureAwait(false)).Contains(row.Id);
        return new FormResponseSummary(row.Id, row.FormVersionId, row.SubjectEmploymentId, row.RespondentEmploymentId, row.ContextType, row.ContextId, row.Status,
            canSeeScore ? row.Score : null, row.SubmittedAt, answers);
    }

    private static FormResponseResult Wrap(PeopleResult result, Guid? id) => result.Outcome is PeopleOutcome.Done or PeopleOutcome.Created or PeopleOutcome.Pending
        ? FormResponseResult.Ok(id ?? Guid.Empty)
        : FormResponseResult.Refused(result.Error ?? "errors.data.invalid_request", result.FieldErrors?.Keys.ToList());

    // ------------------------------------------------------------------ start

    public async Task<PeopleResult> StartAsync(FormResponseStartRequest request, CancellationToken cancellationToken) =>
        (await StartCoreAsync(request, cancellationToken).ConfigureAwait(false)).Result;

    private async Task<(PeopleResult Result, Guid? Id)> StartCoreAsync(FormResponseStartRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(FormPermissions.Respond, ct).ConfigureAwait(false))
        {
            return (PeopleResult.Forbidden(), null);
        }

        if (!Contexts.Contains(request.ContextType))
        {
            return (PeopleResult.Fields(new Dictionary<string, string[]> { ["contextType"] = [ContextInvalid] }), null);
        }

        // A review's answers (context review, the id of a review assignment) are made and read only through the review service (S1.49b, CR-113): a generic start must never reach them.
        if (request.ContextType == FormValues.ContextReview && await db.Set<ReviewAssignment>().AsNoTracking().AnyAsync(a => a.Id == request.ContextId, ct).ConfigureAwait(false))
        {
            return (PeopleResult.Conflict(ReviewAnswerElsewhere), null);
        }

        // The form of a probation review is begun by the review, so that there is one and it is signed with the proposal (R-3661, R-3708).
        if (request.ContextType == FormValues.ContextProbation && await db.Set<ProbationRecord>().AsNoTracking().AnyAsync(p => p.Id == request.ContextId, ct).ConfigureAwait(false))
        {
            return (PeopleResult.Conflict(ProbationElsewhere), null);
        }

        var subject = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == request.SubjectEmploymentId, ct).ConfigureAwait(false);
        if (subject is null || !await scope.AllowsAsync(new FormResponse { CompanyId = subject.CompanyId, SubjectEmploymentId = subject.Id }, FormResponseAccess.Scope, "respond", Source, ct).ConfigureAwait(false))
        {
            return (PeopleResult.NotFound, null);
        }

        // An exit form belongs to an item of the leaver's own offboarding checklist and is the leaver's alone to start (S1.71c, R-1742).
        if (request.ContextType == FormValues.ContextExit && !await IsOwnExitItemAsync(request.ContextId, subject, ct).ConfigureAwait(false))
        {
            return (PeopleResult.Fields(new Dictionary<string, string[]> { ["contextId"] = [ContextInvalid] }), null);
        }

        // And that item takes no other form: the ordinary one would go to the line manager for sign-off (review M1, R-1753).
        if (request.ContextType != FormValues.ContextExit && await ChecklistActions.IsOffboardingItemAsync(db, request.ContextId, ct).ConfigureAwait(false))
        {
            return (PeopleResult.Fields(new Dictionary<string, string[]> { ["contextType"] = [ContextInvalid] }), null);
        }

        if (request.FormVersionId is null && request.FormId is null)
        {
            return (PeopleResult.Fields(new Dictionary<string, string[]> { ["formId"] = [FormRequired] }), null);
        }

        FormVersion? version;
        if (request.FormVersionId is { } versionId)
        {
            version = await db.Set<FormVersion>().AsNoTracking().FirstOrDefaultAsync(v => v.Id == versionId, ct).ConfigureAwait(false);
        }
        else
        {
            var activeId = await db.Set<FormDefinition>().AsNoTracking().Where(f => f.Id == request.FormId && f.CompanyId == subject.CompanyId && !f.IsDeleted && f.IsActive)
                .Select(f => f.ActiveVersionId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            version = activeId is { } id ? await db.Set<FormVersion>().AsNoTracking().FirstOrDefaultAsync(v => v.Id == id, ct).ConfigureAwait(false) : null;
        }

        var form = version is null ? null : await db.Set<FormDefinition>().AsNoTracking().FirstOrDefaultAsync(f => f.Id == version.FormId && f.CompanyId == subject.CompanyId && !f.IsDeleted, ct).ConfigureAwait(false);
        if (version is null || form is null)
        {
            return (PeopleResult.Fields(new Dictionary<string, string[]> { ["formId"] = [FormUnknown] }), null);
        }

        if (version.Status != "active" || !form.IsActive)
        {
            return (PeopleResult.Conflict(NotPublished), null);
        }

        Guid respondent;
        if (request.RespondentEmploymentId is { } given)
        {
            if (!await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == given && e.CompanyId == subject.CompanyId, ct).ConfigureAwait(false))
            {
                return (PeopleResult.Fields(new Dictionary<string, string[]> { ["respondentEmploymentId"] = [SubjectUnknown] }), null);
            }

            respondent = given;
        }
        else
        {
            var own = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && e.CompanyId == subject.CompanyId).Select(e => e.Id).Take(2).ToListAsync(ct).ConfigureAwait(false);
            if (own.Count != 1)
            {
                return (PeopleResult.Fields(new Dictionary<string, string[]> { ["respondentEmploymentId"] = [RespondentRequired] }), null);
            }

            respondent = own[0];
        }

        if (request.ContextType == FormValues.ContextExit && respondent != subject.Id)
        {
            return (PeopleResult.Fields(new Dictionary<string, string[]> { ["respondentEmploymentId"] = [ContextInvalid] }), null);
        }

        // Only the respondent starts their own response; HR (who designs forms) may start one for someone else.
        if (!await IsRespondentOrHrAsync(respondent, subject, ct).ConfigureAwait(false))
        {
            return (PeopleResult.Forbidden(), null);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.form_start:" + request.ContextType + ":" + request.ContextId.ToString("D") + ":" + respondent.ToString("D")}, 0))", ct).ConfigureAwait(false);
        var existing = await db.Set<FormResponse>().AsNoTracking()
            .Where(r => r.ContextType == request.ContextType && r.ContextId == request.ContextId && r.RespondentEmploymentId == respondent && r.SubjectEmploymentId == subject.Id)
            .Select(r => (Guid?)r.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (existing is { } already)
        {
            return (PeopleResult.Conflict(AlreadyStarted, new Dictionary<string, object?> { ["responseId"] = already }), already);
        }

        var now = clock.UtcNow;
        var row = new FormResponse
        {
            Id = Guid.CreateVersion7(now), CompanyId = subject.CompanyId, FormVersionId = version.Id, SubjectEmploymentId = subject.Id, RespondentEmploymentId = respondent,
            ContextType = request.ContextType, ContextId = request.ContextId, Answers = JsonDocument.Parse("{}"), Status = "draft",
            CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
        };
        db.Add(row);
        var saved = await SaveAsync(row, ct, created: true).ConfigureAwait(false);
        if (saved.Outcome == PeopleOutcome.Created)
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        return (saved, row.Id);
    }

    // ------------------------------------------------------------------ save and submit

    public async Task<PeopleResult> SaveAsync(Guid responseId, FormAnswersRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (row, failure, schema, hrPart) = await WritableAsync(responseId, cancellationToken, hrPart: true).ConfigureAwait(false);
        if (row is null)
        {
            return failure!;
        }

        if (request.RowVersion is not { } expected)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Invalid(PersonService.RowVersionRequired);
        }

        if (row.RowVersion != expected)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        // HR's own section of a probation review that somebody else writes (G30, R-3703): the manager's answers and the score stay as the manager left them.
        IReadOnlyList<string> writeRoles = hrPart ? [FormRoles.Hr] : await WriteRolesAsync(row, cancellationToken).ConfigureAwait(false);
        var issues = FormRules.CheckAnswers(schema!, writeRoles, request.Answers, submit: false);
        if (issues.Count > 0)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Fields(ToFields(issues));
        }

        row.Answers = JsonSerializer.SerializeToDocument(Merge(schema!, writeRoles, row.Answers.RootElement, request.Answers));
        row.Score = hrPart ? row.Score : row.ContextType == FormValues.ContextExit ? null // an exit form is not a rating (S1.71c)
            : FormRules.Score(schema!, await ProbationForms.ReviewOfAsync(db, row, cancellationToken).ConfigureAwait(false) is null ? writeRoles : ProbationForms.Signs, row.Answers.RootElement);
        EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
        return await SaveAsync(row, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> SubmitAsync(Guid responseId, bool startSignOff, CancellationToken cancellationToken)
    {
        var (row, failure, schema, _) = await WritableAsync(responseId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return failure!;
        }

        // The form of a probation review is signed with the proposal, in one step (G30).
        if (await ProbationForms.ReviewOfAsync(db, row, cancellationToken).ConfigureAwait(false) is not null)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(WithProposal);
        }

        var writeRoles = await WriteRolesAsync(row, cancellationToken).ConfigureAwait(false);
        var issues = FormRules.CheckAnswers(schema!, writeRoles, row.Answers.RootElement, submit: true);
        if (issues.Count > 0)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Fields(ToFields(issues));
        }

        var now = clock.UtcNow;
        row.Status = "submitted";
        row.SubmittedAt = now;
        row.Score = row.ContextType == FormValues.ContextExit ? null : FormRules.Score(schema!, writeRoles, row.Answers.RootElement); // an exit form is not a rating (S1.71c)
        EmploymentApplier.Bump(row, now, actor.UserId);
        if (!startSignOff || row.ContextType == FormValues.ContextExit)
        {
            return await SaveAsync(row, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            PeopleResult? result = null;
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                var subject = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == row.SubjectEmploymentId, cancellationToken).ConfigureAwait(false);
                var today = await applier.TodayAsync(row.CompanyId, now, cancellationToken).ConfigureAwait(false);
                var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["company"] = JsonSerializer.SerializeToElement(row.CompanyId.ToString()),
                    ["employee_no"] = JsonSerializer.SerializeToElement(subject.EmployeeNo),
                    ["context"] = JsonSerializer.SerializeToElement(row.ContextType),
                };
                if (subject.UserRef is { } user)
                {
                    values["employee"] = JsonSerializer.SerializeToElement(user.ToString());
                }

                if (await LeaveWorkflowValues.LineManagerAsync(db, subject.Id, today, cancellationToken).ConfigureAwait(false) is { } manager)
                {
                    values["line_manager"] = JsonSerializer.SerializeToElement(manager.ToString());
                }

                WorkflowStarted started;
                try
                {
                    started = await workflow.StartAsync(new WorkflowStartRequest(FormValues.ResponseDocumentType, row.Id, row.CompanyId, subject.UserRef is { } u ? [u] : [], values),
                        tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
                }
                catch (WorkflowException ex) when (ex.ErrorKey == "errors.workflow.request_open")
                {
                    // A response returned for correction still has its request: sending it again resumes that request from the first step.
                    started = await workflow.ResubmitAsync(FormValues.ResponseDocumentType, row.Id, values, tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
                }

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                result = new PeopleResult(PeopleOutcome.Pending, Body: new { id = row.Id, status = row.Status, instanceId = started.InstanceId, rowVersion = row.RowVersion });
            }).ConfigureAwait(false);
            return result!;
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

    // ------------------------------------------------------------------ reads

    public async Task<PeopleResult> DetailAsync(Guid responseId, CancellationToken cancellationToken)
    {
        var (row, failure, roles, _) = await ReadableAsync(responseId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return failure ?? PeopleResult.NotFound;
        }

        var version = await db.Set<FormVersion>().AsNoTracking().FirstAsync(v => v.Id == row.FormVersionId, cancellationToken).ConfigureAwait(false);
        var form = await db.Set<FormDefinition>().AsNoTracking().FirstAsync(f => f.Id == version.FormId, cancellationToken).ConfigureAwait(false);
        var (schema, _) = FormRules.ParseSchema(version.Schema.RootElement);
        if (schema is null)
        {
            return PeopleResult.Conflict(SchemaBroken);
        }

        var canSeeScore = row.ContextType != FormValues.ContextExit && (await ScoresShownAsync([row], cancellationToken).ConfigureAwait(false)).Contains(row.Id);
        var writeRoles = await WriteRolesAsync(row, cancellationToken).ConfigureAwait(false);
        if (row.ContextType == FormValues.ContextExit && roles.Contains(FormRoles.Hr))
        {
            await accessLog.RecordAsync("hrm.form_responses", row.Id, ["answers"], "view", 1, cancellationToken).ConfigureAwait(false);
        }

        var subject = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == row.SubjectEmploymentId).Select(e => new { e.EmployeeNo, Mine = e.UserRef == actor.UserId }).FirstAsync(cancellationToken).ConfigureAwait(false);
        var review = await ProbationForms.ReviewOfAsync(db, row, cancellationToken).ConfigureAwait(false);
        var hrPart = await HrPartOpenAsync(row, cancellationToken).ConfigureAwait(false);
        var others = row.Status == "draft" && review is not null && !await ProbationForms.WrittenByAsync(db, row, actor.UserId, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employeeNo = subject.EmployeeNo, mine = subject.Mine,
            // G30: the form of a probation review goes with the proposal, and the questions HR may answer now in a form somebody else writes; HR may begin one of its own instead (R-3703).
            probationId = subject.Mine ? null : review?.Id,
            mayBeginAnew = others && hrPart,
            hrQuestions = hrPart ? FormRules.HrPart(schema).Blocks.Where(b => b.Kind != FormBlockKinds.Section).Select(b => b.Id).ToList() : [],
            id = row.Id, status = row.Status, formVersionId = row.FormVersionId, subjectEmploymentId = row.SubjectEmploymentId, respondentEmploymentId = row.RespondentEmploymentId,
            contextType = row.ContextType, contextId = row.ContextId, submittedAt = row.SubmittedAt, score = canSeeScore ? row.Score : null, rowVersion = row.RowVersion,
            canEdit = row.Status == "draft" && !others && await CanWriteAsync(row, cancellationToken).ConfigureAwait(false),
            answers = FormRules.ReduceAnswers(schema, roles, row.Answers.RootElement),
            form = FormService.View(form, version, schema, row.Status == "draft" && !others ? writeRoles : roles),
        });
    }

    public async Task<PeopleResult> ListAsync(Guid? subjectEmploymentId, string? contextType, Guid? contextId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(FormPermissions.Respond, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var query = db.Set<FormResponse>().AsNoTracking().Where(r => r.ContextType != FormValues.ContextReview || !db.Set<ReviewAssignment>().Any(a => a.Id == r.ContextId)).AsQueryable();
        if (subjectEmploymentId is { } subject)
        {
            query = query.Where(r => r.SubjectEmploymentId == subject);
        }

        if (!string.IsNullOrEmpty(contextType))
        {
            query = query.Where(r => r.ContextType == contextType);
        }

        if (contextId is { } context)
        {
            query = query.Where(r => r.ContextId == context);
        }

        query = await scope.ApplyAsync(query, FormResponseAccess.Scope, "respond", Source, cancellationToken).ConfigureAwait(false);
        var rows = await query.OrderByDescending(r => r.CreatedAt).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);
        var hrIds = await DesignedAsync(rows, cancellationToken).ConfigureAwait(false);
        var mine = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId).Select(e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var respondentUsers = await UsersAsync(rows.Select(r => r.RespondentEmploymentId).OfType<Guid>().Distinct().ToList(), cancellationToken).ConfigureAwait(false);
        // A person reviewed by someone else sees that response only once it is signed off (locked); the respondent and HR always see theirs.
        var visible = rows.Where(r => hrIds.Contains(r.Id) || (r.RespondentEmploymentId is { } rid && respondentUsers.GetValueOrDefault(rid) == actor.UserId) || !mine.Contains(r.SubjectEmploymentId) || r.Status == "locked").ToList();
        var exits = visible.Where(r => r.ContextType == FormValues.ContextExit).ToList();
        if (exits.Count > 0)
        {
            var readable = await ExitReadableAsync(exits.Select(r => (r.CompanyId, r.SubjectEmploymentId)), cancellationToken).ConfigureAwait(false);
            visible = visible.Where(r => r.ContextType != FormValues.ContextExit || mine.Contains(r.SubjectEmploymentId)
                || (r.Status != "draft" && readable.Contains(r.SubjectEmploymentId))).ToList(); // review L3: HR does not see that a form was begun
        }

        var signed = visible.Where(r => r.ContextType == FormValues.ContextProbation && mine.Contains(r.SubjectEmploymentId) && !(r.RespondentEmploymentId is { } own && mine.Contains(own))).Select(r => r.Id).ToList();
        if (signed.Count > 0)
        {
            var untold = await ProbationForms.UntoldAsync(db, signed, cancellationToken).ConfigureAwait(false);
            visible = visible.Where(r => !untold.Contains(r.Id)).ToList(); // G30, R-1748
        }

        var subjects = visible.Select(r => r.SubjectEmploymentId).Distinct().ToList();
        var numbers = await db.Set<Employment>().AsNoTracking().Where(e => subjects.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, cancellationToken).ConfigureAwait(false);
        var scoresShown = await ScoresShownAsync(visible.Where(r => r.ContextType != FormValues.ContextExit).ToList(), cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = visible.Select(r => new
            {
                id = r.Id, status = r.Status, formVersionId = r.FormVersionId, subjectEmploymentId = r.SubjectEmploymentId, respondentEmploymentId = r.RespondentEmploymentId,
                employeeNo = numbers.GetValueOrDefault(r.SubjectEmploymentId), mine = mine.Contains(r.SubjectEmploymentId),
                contextType = r.ContextType, contextId = r.ContextId, submittedAt = r.SubmittedAt, score = scoresShown.Contains(r.Id) ? r.Score : null,
            }).ToList(),
        });
    }

    // ------------------------------------------------------------------ sign-off (called by the workflow handler on its transaction)

    // ------------------------------------------------------------------ helpers

    private async Task<(FormResponse? Row, PeopleResult? Failure, FormSchemaDocument? Schema, bool HrPart)> WritableAsync(Guid responseId, CancellationToken ct, bool hrPart = false)
    {
        if (!await permissions.HasPermissionAsync(FormPermissions.Respond, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden(), null, false);
        }

        var row = await db.Set<FormResponse>().FirstOrDefaultAsync(r => r.Id == responseId, ct).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, FormResponseAccess.Scope, "respond", Source, ct).ConfigureAwait(false))
        {
            db.ChangeTracker.Clear();
            return (null, PeopleResult.NotFound, null, false);
        }

        if (await IsReviewAnswerAsync(row, ct).ConfigureAwait(false))
        {
            db.ChangeTracker.Clear();
            return (null, PeopleResult.NotFound, null, false);
        }

        if (!await CanWriteAsync(row, ct).ConfigureAwait(false))
        {
            db.ChangeTracker.Clear();
            // Neither a leaver's exit form nor the review of one's own probation is said to exist.
            var unsaid = row.ContextType == FormValues.ContextExit || (row.ContextType == FormValues.ContextProbation && await IsMineAsync(row.SubjectEmploymentId, ct).ConfigureAwait(false));
            return (null, unsaid ? PeopleResult.NotFound : PeopleResult.Forbidden(NotYours), null, false);
        }

        var hr = hrPart && await HrPartOpenAsync(row, ct).ConfigureAwait(false);
        if (!hr && hrPart && row.Status == "draft" && await ProbationForms.ReviewOfAsync(db, row, ct).ConfigureAwait(false) is not null && !await ProbationForms.WrittenByAsync(db, row, actor.UserId, ct).ConfigureAwait(false))
        {
            db.ChangeTracker.Clear();
            return (null, PeopleResult.Forbidden(NotYours), null, false);
        }

        if (row.Status != "draft" && !hr)
        {
            db.ChangeTracker.Clear();
            return (null, PeopleResult.Conflict(NotDraft), null, false);
        }

        // A draft begun for an offboarding item before the confidential exit form existed is never sent: the leaver starts the exit form instead (R-1753).
        if (row.ContextType == FormValues.ContextOnboarding && await ChecklistActions.IsOffboardingItemAsync(db, row.ContextId, ct).ConfigureAwait(false))
        {
            db.ChangeTracker.Clear();
            return (null, PeopleResult.Conflict(ContextInvalid), null, false);
        }

        var (schema, _) = await SchemaOfAsync(row.FormVersionId, ct).ConfigureAwait(false);
        if (schema is null)
        {
            db.ChangeTracker.Clear();
            return (null, PeopleResult.Conflict(SchemaBroken), null, false);
        }

        return (row, null, hr ? FormRules.HrPart(schema) : schema, hr);
    }

    /// <summary>
    /// Whether the caller, as HR, may answer HR's own section now, and only that: the form of an open probation review that somebody else writes, or whose proposal waits for the sign-off (G30). The
    /// manager's part belongs to whoever signs it (R-3703).
    /// </summary>
    private async Task<bool> HrPartOpenAsync(FormResponse row, CancellationToken ct) =>
        row.Status != "locked" && await DesignsAsync(row, ct).ConfigureAwait(false) && await ProbationForms.ReviewOfAsync(db, row, ct).ConfigureAwait(false) is { } review
        && (row.Status == "submitted" ? ProbationForms.Waits(review)
            : ProbationForms.OpenStatuses.Contains(review.Status) && !await ProbationForms.WrittenByAsync(db, row, actor.UserId, ct).ConfigureAwait(false));

    private async Task<(FormResponse? Row, PeopleResult? Failure, List<string> Roles, bool Hr)> ReadableAsync(Guid responseId, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(FormPermissions.Respond, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden(), [], false);
        }

        var row = await db.Set<FormResponse>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == responseId, ct).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, FormResponseAccess.Scope, "respond", Source, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound, [], false);
        }

        if (await IsReviewAnswerAsync(row, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound, [], false);
        }

        if (row.ContextType == FormValues.ContextExit)
        {
            // The leaver: their own draft; once sent, only that it was sent (no section, no answer). Somebody else: exit data in scope, and only what was sent.
            if (await IsMineAsync(row.SubjectEmploymentId, ct).ConfigureAwait(false))
            {
                return (row, null, row.Status == "draft" ? [FormRoles.Employee] : [], false);
            }

            return row.Status != "draft" && (await ExitReadableAsync([(row.CompanyId, row.SubjectEmploymentId)], ct).ConfigureAwait(false)).Count > 0
                ? (row, null, [.. FormRoles.All], true)
                : (null, PeopleResult.NotFound, [], false);
        }

        var hr = await DesignsAsync(row, ct).ConfigureAwait(false);
        var subjectIsMe = await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == row.SubjectEmploymentId && e.UserRef == actor.UserId, ct).ConfigureAwait(false);
        var respondentIsMe = row.RespondentEmploymentId is { } rid && await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == rid && e.UserRef == actor.UserId, ct).ConfigureAwait(false);
        if (!hr && subjectIsMe && !respondentIsMe && row.Status != "locked")
        {
            // What a manager wrote about the employee stays with the manager and HR until it is signed off.
            return (null, PeopleResult.NotFound, [], false);
        }

        if (subjectIsMe && !respondentIsMe && row.ContextType == FormValues.ContextProbation && (await ProbationForms.UntoldAsync(db, [row.Id], ct).ConfigureAwait(false)).Count > 0)
        {
            return (null, PeopleResult.NotFound, [], false); // "not confirmed" is not first learned from the signed form (G30, R-1748)
        }

        List<string> roles = hr ? [.. FormRoles.All] : subjectIsMe ? [FormRoles.Employee] : [FormRoles.Manager];
        return (row, null, roles, hr);
    }

    /// <summary>True for the answer of a review assignment (context review, the id of an assignment): the review service alone makes, reads and locks it, so who rated is never reachable from here (S1.49b, CR-113).</summary>
    private async Task<bool> IsReviewAnswerAsync(FormResponse row, CancellationToken ct) =>
        row.ContextType == FormValues.ContextReview && await db.Set<ReviewAssignment>().AsNoTracking().AnyAsync(a => a.Id == row.ContextId, ct).ConfigureAwait(false);

    private Task<bool> IsMineAsync(Guid employmentId, CancellationToken ct) =>
        db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == employmentId && e.UserRef == actor.UserId, ct);

    /// <summary>Whether the item is a form item for the leaver on this employment's own offboarding checklist, and the caller is that leaver.</summary>
    private async Task<bool> IsOwnExitItemAsync(Guid itemId, Employment subject, CancellationToken ct) =>
        subject.UserRef == actor.UserId && await (from i in db.Set<ChecklistItem>().AsNoTracking()
                                                  join c in db.Set<Checklist>().AsNoTracking() on i.ChecklistId equals c.Id
                                                  where i.Id == itemId && i.OwnerKind == ChecklistOwnerKinds.Employee && (i.ActionKind == ChecklistActionKinds.Form || i.ActionKind == ChecklistActionKinds.Survey)
                                                      && c.EmploymentId == subject.Id && c.Kind == ChecklistStatuses.Offboarding && c.Status != ChecklistStatuses.Cancelled
                                                  select i.Id).AnyAsync(ct).ConfigureAwait(false);

    /// <summary>The leavers, never the caller, whose exit data the caller may read (<c>hrm.separations.exit_data</c> and its data scope): the authorised HR roles of FR-HRM-ONB-05.</summary>
    private async Task<HashSet<Guid>> ExitReadableAsync(IEnumerable<(Guid Company, Guid Employment)> leavers, CancellationToken ct)
    {
        var allowed = new HashSet<Guid>();
        if (!await permissions.HasPermissionAsync(SeparationPermissions.ExitData, ct).ConfigureAwait(false))
        {
            return allowed;
        }

        foreach (var (company, employment) in leavers.Distinct())
        {
            if (!await IsMineAsync(employment, ct).ConfigureAwait(false)
                && await scope.AllowsAsync(new Separation { CompanyId = company, EmploymentId = employment }, SeparationAccess.Scope, "exit_data", Source, ct).ConfigureAwait(false))
            {
                allowed.Add(employment);
            }
        }

        return allowed;
    }

    private async Task<List<string>> WriteRolesAsync(FormResponse row, CancellationToken ct)
    {
        if (row.RespondentEmploymentId == row.SubjectEmploymentId)
        {
            return [FormRoles.Employee];
        }

        return await DesignsAsync(row, ct).ConfigureAwait(false) ? [FormRoles.Manager, FormRoles.Hr] : [FormRoles.Manager];
    }

    private async Task<bool> CanWriteAsync(FormResponse row, CancellationToken ct) => row.ContextType == FormValues.ContextExit
        ? await IsMineAsync(row.SubjectEmploymentId, ct).ConfigureAwait(false)
        : await DesignsAsync(row, ct).ConfigureAwait(false)
        || (row.RespondentEmploymentId is { } rid && await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == rid && e.UserRef == actor.UserId, ct).ConfigureAwait(false));

    /// <summary>
    /// Whether the caller is HR (designs forms) for the person of this response: the right of a role for another company does not count (S1.84c, R-2600), and nobody is HR for a form about
    /// themself (G30).
    /// </summary>
    private async Task<bool> DesignsAsync(FormResponse row, CancellationToken ct) =>
        await permissions.HasPermissionAsync(FormPermissions.Design, ct).ConfigureAwait(false)
        && await scope.AllowsAsync(row, FormResponseAccess.Scope.AskedBy(FormPermissions.Design), "design", Source, ct).ConfigureAwait(false)
        && !await IsMineAsync(row.SubjectEmploymentId, ct).ConfigureAwait(false);

    private async Task<HashSet<Guid>> DesignedAsync(IReadOnlyList<FormResponse> rows, CancellationToken ct)
    {
        var ids = new HashSet<Guid>();
        foreach (var row in rows)
        {
            if (await DesignsAsync(row, ct).ConfigureAwait(false))
            {
                ids.Add(row.Id);
            }
        }

        return ids;
    }

    private async Task<bool> IsRespondentOrHrAsync(Guid respondent, Employment subject, CancellationToken ct) =>
        await DesignsAsync(new FormResponse { CompanyId = subject.CompanyId, SubjectEmploymentId = subject.Id }, ct).ConfigureAwait(false)
        || await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == respondent && e.UserRef == actor.UserId, ct).ConfigureAwait(false);

    private async Task<Dictionary<Guid, Guid?>> UsersAsync(List<Guid> employmentIds, CancellationToken ct) =>
        await db.Set<Employment>().AsNoTracking().Where(e => employmentIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.UserRef, ct).ConfigureAwait(false);

    private async Task<(FormSchemaDocument? Schema, FormVersion? Version)> SchemaOfAsync(Guid versionId, CancellationToken ct)
    {
        var version = await db.Set<FormVersion>().AsNoTracking().FirstOrDefaultAsync(v => v.Id == versionId, ct).ConfigureAwait(false);
        return version is null ? (null, null) : (FormRules.ParseSchema(version.Schema.RootElement).Schema, version);
    }

    /// <summary>
    /// The responses whose score the caller may read. The score is a rating, so it is sensitive personal data: shown only to a caller whose role opens it (GHR-02, GHR-06),
    /// judged row by row by the roles whose data scope covers the response (R-534 review H1), never by merging every role of the company. Every caller passes rows the
    /// respond scope already let through.
    /// </summary>
    private async Task<HashSet<Guid>> ScoresShownAsync(List<FormResponse> rows, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var plan = await fields.PlanAsync(FormResponseAccess.Fields, FormResponseAccess.Scope, "respond", Source, ct).ConfigureAwait(false);
        var maps = await plan.ResolveAsync(rows, Source, ct).ConfigureAwait(false);
        return [.. rows.Where((_, i) => maps[i].Of("score") >= FieldAccessLevel.ReadOnly).Select(r => r.Id)];
    }

    /// <summary>The stored answers with the blocks <paramref name="roles"/> may answer replaced by the new ones; answers of other roles' sections are kept as they were.</summary>
    private static Dictionary<string, JsonElement> Merge(FormSchemaDocument schema, IReadOnlyCollection<string> roles, JsonElement stored, JsonElement given)
    {
        var mine = FormRules.Visible(schema, roles).Select(b => b.Id).ToHashSet(StringComparer.Ordinal);
        var merged = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (stored.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in stored.EnumerateObject().Where(p => !mine.Contains(p.Name)))
            {
                merged[p.Name] = p.Value.Clone();
            }
        }

        foreach (var p in given.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null))
        {
            merged[p.Name] = p.Value.Clone();
        }

        return merged;
    }

    private static Dictionary<string, string[]> ToFields(IEnumerable<FormIssue> issues) =>
        issues.GroupBy(i => i.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Select(i => i.Key).Distinct(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);

    private async Task<PeopleResult> SaveAsync(FormResponse row, CancellationToken ct, bool created = false)
    {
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

        return new PeopleResult(created ? PeopleOutcome.Created : PeopleOutcome.Done, Body: new { id = row.Id, status = row.Status, rowVersion = row.RowVersion });
    }
}

/// <summary>
/// The end of a sign-off of a response (document type <c>hrm.form_response</c>, slice S1.48 Build item 3; FR-XM-32), on the deciding transaction: approved locks the response for good;
/// returned, rejected or cancelled sends it back to its respondent as a draft ("return for correction").
/// </summary>
internal sealed class FormResponseHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : IWorkflowOutcomeHandler
{
    public string DocumentType => FormValues.ResponseDocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await Payroll.PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var row = await db.Set<FormResponse>().FirstOrDefaultAsync(r => r.Id == outcome.DocumentId && r.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.data.not_found");
        if (!ReturnedRequests.GoesOn(outcome, row.Status == "submitted", false, FormResponseService.NotSubmitted))
        {
            return;
        }

        row.Status = outcome.Outcome == WorkflowOutcomes.Approved ? "locked" : "draft";
        if (row.Status == "draft")
        {
            row.SubmittedAt = null;
        }

        EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
