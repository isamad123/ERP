using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Forms;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Application.Separations;
using Erp.Hrm.Contracts.Forms;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Contracts.Separations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Access;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Forms;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Leave;
using Erp.Hrm.Infrastructure.People;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Separations;

/// <summary>
/// The probation outcome (slice S1.25b Build item 8, ruling Q8; FR-HRM-ONB-12). At the end of a probation the line manager (or HR) proposes confirm, extend to a new last day, or not confirm,
/// with comments (and the form the policy names, G30); HR signs the proposal off through the route of document type <c>hrm.probation_review</c> (the person
/// reviewed and the proposer never decide it: FR-XM-32). The extension may not run past the <c>probation</c> policy's longest extension (no policy limit: none). Nothing in the employment
/// changes before the sign-off. Where the policy names a form (G30, <see cref="ProbationForms"/>), the manager signs it with the proposal and HR with the sign-off. While a proposal is open the
/// direct ways to end or extend the probation are shut (R-3702).
/// </summary>
internal sealed class ProbationReviewService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IWorkflowService workflow,
    IWorkflowRestart restart,
    IPolicyResolver policies,
    EmploymentApplier applier) : IProbationReviewService
{
    private const int PageLimit = 200;
    private static readonly string[] OpenStatuses = ProbationForms.OpenStatuses;

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(ProbationQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(SeparationPermissions.ProbationRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var q = await scope.ApplyAsync(db.Set<ProbationRecord>().AsNoTracking(), ProbationRecordAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var own = OwnRows.OfPerson(db, actor.UserId);
        q = q.Where(p => !own.Any(e => e.Id == p.EmploymentId)); // what is proposed about somebody is not for them (R-1754)
        q = string.IsNullOrEmpty(query.Status) ? q.Where(p => OpenStatuses.Contains(p.Status)) : q.Where(p => p.Status == query.Status);
        if (query.Waiting)
        {
            q = q.Where(p => p.ProposedOutcome != null && p.WorkflowInstanceId != null && p.ProposedAt != null && OpenStatuses.Contains(p.Status) && (p.ProposedExtensionTo == null || p.ProposedExtensionTo > (p.ExtendedTo ?? p.EndDate))); // ProbationForms.Proposed
        }

        var total = await q.CountAsync(cancellationToken).ConfigureAwait(false);
        var pageSize = Math.Clamp(query.PageSize <= 0 ? 50 : query.PageSize, 1, PageLimit);
        var rows = await q.OrderBy(p => p.ExtendedTo ?? p.EndDate).ThenBy(p => p.Id).Skip((Math.Max(1, query.Page) - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken).ConfigureAwait(false);
        var employmentIds = rows.Select(r => r.EmploymentId).Distinct().ToList();
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => employmentIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, cancellationToken).ConfigureAwait(false);
        var personIds = employments.Values.Select(e => e.PersonId).Distinct().ToList();
        var names = await db.Set<Person>().AsNoTracking().Where(p => personIds.Contains(p.Id)).Select(p => new { p.Id, p.FirstName, p.MiddleName, p.LastName }).ToDictionaryAsync(p => p.Id, cancellationToken).ConfigureAwait(false);
        var forms = await ProbationForms.ViewsAsync(db, rows, await CodesAsync(rows, cancellationToken).ConfigureAwait(false), actor.UserId, cancellationToken).ConfigureAwait(false);
        var items = rows.Select(p =>
        {
            var e = employments[p.EmploymentId];
            var done = OpenStatuses.Contains(p.Status) && !ProbationForms.Proposed(p); // the proposal of the review before the extension, on a record extended before R-3701
            var name = names.TryGetValue(e.PersonId, out var n) ? string.Join(' ', new[] { n.FirstName, n.MiddleName, n.LastName }.Where(x => !string.IsNullOrWhiteSpace(x))) : null;
            return new ProbationView(p.Id, p.CompanyId, p.EmploymentId, e.EmployeeNo, name, p.StartDate, p.EndDate, p.ExtendedTo, p.ExtendedTo ?? p.EndDate, p.Status, p.DecisionDate, done ? null : p.ProposedOutcome,
                done ? null : p.ProposedExtensionTo, done ? null : p.ProposalComments, done ? null : p.ProposedAt, done ? null : p.WorkflowInstanceId, ProbationForms.Waits(p), p.RowVersion, ProbationForms.SentBack(p), forms.GetValueOrDefault(p.Id));
        }).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new ProbationPage(items, total));
    }

    /// <summary>The form the policy names today for each person whose probation is still open.</summary>
    private async Task<Dictionary<Guid, string?>> CodesAsync(IEnumerable<ProbationRecord> rows, CancellationToken ct)
    {
        var codes = new Dictionary<Guid, string?>();
        var todays = new Dictionary<Guid, DateOnly>();
        foreach (var row in rows.Where(r => OpenStatuses.Contains(r.Status)))
        {
            if (!todays.TryGetValue(row.CompanyId, out var today))
            {
                todays[row.CompanyId] = today = await applier.TodayAsync(row.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
            }

            codes[row.EmploymentId] = await ProbationForms.CodeAsync(policies, row.EmploymentId, today, ct).ConfigureAwait(false);
        }

        return codes;
    }

    public async Task<PeopleResult> FormAsync(Guid probationId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SeparationPermissions.ProbationRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<ProbationRecord>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == probationId, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, ProbationRecordAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false)
            || await OwnRows.OfPerson(db, actor.UserId).AnyAsync(e => e.Id == row.EmploymentId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var views = await ProbationForms.ViewsAsync(db, [row], await CodesAsync([row], cancellationToken).ConfigureAwait(false), actor.UserId, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { reviewForm = views.GetValueOrDefault(row.Id) });
    }

    public async Task<PeopleResult> StartFormAsync(Guid probationId, bool anew, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SeparationPermissions.ProbationPropose, cancellationToken).ConfigureAwait(false)
            || !await permissions.HasPermissionAsync(FormPermissions.Respond, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.probation_records where id = {probationId} for update", cancellationToken).ConfigureAwait(false); // one form per review
        var row = await db.Set<ProbationRecord>().FirstOrDefaultAsync(p => p.Id == probationId, cancellationToken).ConfigureAwait(false);
        var subject = row is null ? null : new FormResponse { CompanyId = row.CompanyId, SubjectEmploymentId = row.EmploymentId };
        if (row is null || subject is null || !await scope.AllowsAsync(row, ProbationRecordAccess.Scope, "propose", Source, cancellationToken).ConfigureAwait(false)
            || !await scope.AllowsAsync(subject, FormResponseAccess.Scope, "respond", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await OwnRows.OfPerson(db, actor.UserId).AnyAsync(e => e.Id == row.EmploymentId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(SeparationErrors.OwnSeparation);
        }

        if (!OpenStatuses.Contains(row.Status))
        {
            return PeopleResult.Conflict(SeparationErrors.ProbationNotWaiting);
        }

        if (ProbationForms.Waits(row))
        {
            return PeopleResult.Conflict(SeparationErrors.ProbationWaiting);
        }

        var now = clock.UtcNow;
        var today = await applier.TodayAsync(row.CompanyId, now, cancellationToken).ConfigureAwait(false);
        if (await ProbationForms.CodeAsync(policies, row.EmploymentId, today, cancellationToken).ConfigureAwait(false) is not { } code)
        {
            return PeopleResult.Conflict(SeparationErrors.ReviewFormNone);
        }

        var manager = await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => a.EmploymentId == row.EmploymentId && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today))
            .Select(a => a.ManagerEmploymentId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var mine = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId && e.CompanyId == row.CompanyId).OrderByDescending(e => e.IsPrimary).ThenBy(e => e.Id)
            .Select(e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var isManager = manager is { } m && mine.Contains(m);
        var hr = await IsFormHrAsync(subject, cancellationToken).ConfigureAwait(false);
        var begun = row.ReviewFormResponseId is { } linked ? await db.Set<FormResponse>().FirstOrDefaultAsync(r => r.Id == linked, cancellationToken).ConfigureAwait(false) : null;
        if (begun is { Status: "draft" })
        {
            if (await ProbationForms.WrittenByAsync(db, begun, actor.UserId, cancellationToken).ConfigureAwait(false) || (hr && !anew))
            {
                return new PeopleResult(PeopleOutcome.Done, Body: new { responseId = begun.Id, started = false });
            }

            // A new line manager begins anew, and so does HR when it asks to (R-3703): the draft of the one before goes. HR's draft (nobody named) and the present manager's stay theirs for everybody else.
            if (!hr && (!isManager || begun.RespondentEmploymentId is null || begun.RespondentEmploymentId == manager))
            {
                return PeopleResult.Conflict(SeparationErrors.ReviewFormOther);
            }

            row.ReviewFormResponseId = null;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            db.Remove(begun);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (await ProbationForms.PublishedAsync(db, row.CompanyId, code, cancellationToken).ConfigureAwait(false) is not { } form)
        {
            return PeopleResult.Conflict(SeparationErrors.ReviewFormMissing);
        }

        if (!hr && mine.Count == 0)
        {
            return PeopleResult.Conflict(FormResponseService.RespondentRequired);
        }

        subject.Id = Guid.CreateVersion7(now);
        subject.FormVersionId = form.Version;
        subject.RespondentEmploymentId = hr && !isManager ? null : isManager ? manager : mine[0];
        subject.ContextType = FormValues.ContextProbation;
        subject.ContextId = row.Id;
        subject.Answers = JsonDocument.Parse("{}");
        subject.Status = "draft";
        (subject.CreatedAt, subject.CreatedBy, subject.UpdatedAt, subject.UpdatedBy, subject.RowVersion) = (now, actor.UserId, now, actor.UserId, 1);
        db.Add(subject);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false); // before the row whose foreign key names it
        row.ReviewFormResponseId = subject.Id;
        EmploymentApplier.Bump(row, now, actor.UserId);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: new { responseId = subject.Id, started = true });
    }

    /// <summary>HR for the forms about this person (the caller was asked before whether it is themself).</summary>
    private async Task<bool> IsFormHrAsync(FormResponse subject, CancellationToken ct) =>
        await permissions.HasPermissionAsync(FormPermissions.Design, ct).ConfigureAwait(false)
        && await scope.AllowsAsync(subject, FormResponseAccess.Scope.AskedBy(FormPermissions.Design), "design", Source, ct).ConfigureAwait(false);

    /// <summary>The form that is signed with this proposal, still a draft and complete, or why there is none; both null where the policy names no form.</summary>
    private async Task<(FormResponse? Form, FormSchemaDocument? Schema, PeopleResult? Refusal)> SignedFormAsync(ProbationRecord row, long? read, DateOnly today, CancellationToken ct)
    {
        if (await ProbationForms.CodeAsync(policies, row.EmploymentId, today, ct).ConfigureAwait(false) is null)
        {
            return (null, null, null);
        }

        var form = row.ReviewFormResponseId is { } id ? await db.Set<FormResponse>().FirstOrDefaultAsync(r => r.Id == id, ct).ConfigureAwait(false) : null;
        if (form is not { Status: "draft" })
        {
            return (null, null, PeopleResult.Conflict(SeparationErrors.ReviewFormFirst));
        }

        // The signature stands under what the signer wrote and read (R-3703).
        if (!await ProbationForms.WrittenByAsync(db, form, actor.UserId, ct).ConfigureAwait(false))
        {
            return (null, null, PeopleResult.Conflict(SeparationErrors.ReviewFormOther));
        }

        if (read is not { } version_)
        {
            return (null, null, PeopleResult.Fields(new Dictionary<string, string[]> { ["formRowVersion"] = [PersonService.RowVersionRequired] }));
        }

        if (version_ != form.RowVersion)
        {
            return (null, null, PeopleResult.Conflict(SeparationErrors.ReviewFormChanged));
        }

        var version = await db.Set<FormVersion>().AsNoTracking().FirstAsync(v => v.Id == form.FormVersionId, ct).ConfigureAwait(false);
        var schema = FormRules.ParseSchema(version.Schema.RootElement).Schema;
        return schema is null ? (null, null, PeopleResult.Conflict(FormResponseService.SchemaBroken))
            : !ProbationForms.ManagerPartComplete(schema, form) ? (null, null, PeopleResult.Conflict(SeparationErrors.ReviewFormIncomplete, new Dictionary<string, object?> { ["responseId"] = form.Id }))
            : (form, schema, null);
    }

    public async Task<PeopleResult> ProposeAsync(Guid probationId, ProbationProposal request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(SeparationPermissions.ProbationPropose, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<ProbationRecord>().FirstOrDefaultAsync(p => p.Id == probationId, cancellationToken).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, ProbationRecordAccess.Scope, "propose", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == row.EmploymentId, cancellationToken).ConfigureAwait(false);
        if (await OwnRows.OfPerson(db, actor.UserId).AnyAsync(e => e.Id == employment.Id, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(SeparationErrors.OwnSeparation); // nobody proposes the outcome of their own probation (FR-XM-32)
        }

        if (!OpenStatuses.Contains(row.Status) || employment.Status is not ("active" or "on_notice"))
        {
            return PeopleResult.Conflict(SeparationErrors.ProbationNotWaiting);
        }

        if (ProbationForms.Waits(row))
        {
            return PeopleResult.Conflict(SeparationErrors.ProbationWaiting);
        }

        if (request.RowVersion is { } version && version != row.RowVersion)
        {
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        var now = clock.UtcNow;
        var today = await applier.TodayAsync(row.CompanyId, now, cancellationToken).ConfigureAwait(false);
        var resolution = await policies.ResolveAsync(employment.Id, ProbationPolicy.Type, row.StartDate, cancellationToken).ConfigureAwait(false);
        var errors = SeparationRules.CheckProposal(request, row.ExtendedTo ?? row.EndDate, ProbationPolicy.ExtensionMonthsMax(SeparationRules.FirstMatch(resolution)));
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var (form, schema, refusal) = await SignedFormAsync(row, request.FormRowVersion, today, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        if (form is not null)
        {
            form.Status = "submitted";
            form.SubmittedAt = now;
            form.Score = FormRules.Score(schema!, ProbationForms.Signs, form.Answers.RootElement);
            EmploymentApplier.Bump(form, now, actor.UserId);
        }

        // Sent back by HR: whoever proposed sends the same request again; anybody else who may propose ends it and starts a new one (R-3707: the line manager changed, or HR takes over).
        var again = ProbationForms.SentBack(row);
        var other = again && row.ProposedBy != actor.UserId;
        row.ProposedOutcome = request.Outcome;
        row.ProposedExtensionTo = request.Outcome == "extend" ? request.ExtendTo : null;
        row.ProposalComments = string.IsNullOrWhiteSpace(request.Comments) ? null : request.Comments.Trim();
        row.ProposedBy = actor.UserId;
        row.ProposedAt = now;
        EmploymentApplier.Bump(row, now, actor.UserId);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["company"] = JsonSerializer.SerializeToElement(row.CompanyId.ToString()),
                ["employment"] = JsonSerializer.SerializeToElement(employment.Id.ToString()),
                ["employee_no"] = JsonSerializer.SerializeToElement(employment.EmployeeNo),
                ["outcome"] = JsonSerializer.SerializeToElement(request.Outcome),
                ["probation_end"] = JsonSerializer.SerializeToElement((row.ExtendedTo ?? row.EndDate).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            };
            if (employment.UserRef is { } subject)
            {
                values["employee"] = JsonSerializer.SerializeToElement(subject.ToString());
            }

            var users = await OwnRows.UsersOfAsync(db, employment.PersonId, cancellationToken).ConfigureAwait(false);
            var ask = new WorkflowStartRequest(SeparationEvents.ProbationDocumentType, row.Id, row.CompanyId, users, values);
            var started = other ? await restart.RestartReturnedAsync(ask, "another person proposes the outcome", tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false)
                : again ? await workflow.ResubmitAsync(SeparationEvents.ProbationDocumentType, row.Id, values, tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false)
                : await workflow.StartAsync(ask, tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
            row.WorkflowInstanceId = started.InstanceId;
            applier.RaiseFor(SeparationEvents.ProbationProposed, "hrm.probation_record", row.Id, now, actor.UserId, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["probation_id"] = row.Id,
                ["company_id"] = row.CompanyId,
                ["employee_no"] = employment.EmployeeNo,
                ["outcome"] = request.Outcome,
                ["withheld_from"] = users,
                ["link"] = "/people/probations",
            });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            return PeopleResult.Conflict(PersonService.Concurrency);
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey);
        }

        return new PeopleResult(PeopleOutcome.Pending, Body: new { id = row.Id, outcome = row.ProposedOutcome, instanceId = row.WorkflowInstanceId, rowVersion = row.RowVersion });
    }
}

/// <summary>
/// The end of HR's sign-off of a probation proposal (document type <c>hrm.probation_review</c>, slice S1.25b; FR-HRM-ONB-12), on the deciding transaction. Approved: <b>confirm</b> records a confirmation
/// event (which closes the probation as confirmed), <b>extend</b> moves the probation's last day, <b>not confirm</b> closes it as not confirmed and starts a separation of kind termination on its own route.
/// Rejected or withdrawn: the proposal is cleared so a new one can be made. Returned: the proposer corrects it and proposes again. The review form (G30) is locked by the approval, which waits for
/// HR's own answers; every other end makes it a draft again. A request whose probation moved on without it (a confirmation that was already on its way, a transfer; before R-3702 also the direct ways)
/// can still be rejected, withdrawn or cancelled, never approved.
/// </summary>
internal sealed class ProbationReviewHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : IWorkflowOutcomeHandler
{
    public const string ExitReason = "probation_not_confirmed";

    public string DocumentType => SeparationEvents.ProbationDocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await LeaveOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var row = await db.Set<ProbationRecord>().FirstOrDefaultAsync(p => p.Id == outcome.DocumentId && p.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException(SeparationErrors.ProbationNone);
        try
        {
            await EndAsync(db, row, outcome, transaction, cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new WorkflowException("errors.workflow.busy"); // HR saved an answer, or somebody proposed, in this very moment (R-3708)
        }
    }

    private async Task EndAsync(HrmDbContext db, ProbationRecord row, WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        var over = !ProbationForms.Waits(row) && !outcome.WasReturned && row.WorkflowInstanceId == outcome.InstanceId && outcome.Outcome is WorkflowOutcomes.Rejected or WorkflowOutcomes.Cancelled;
        if (!over && !ReturnedRequests.GoesOn(outcome, ProbationForms.Waits(row), ProbationForms.SentBack(row) && row.WorkflowInstanceId == outcome.InstanceId, SeparationErrors.ProbationNotWaiting))
        {
            return;
        }

        var now = clock.UtcNow;
        await SignFormAsync(db, row, outcome.Outcome == WorkflowOutcomes.Approved, now, cancellationToken).ConfigureAwait(false);
        switch (outcome.Outcome)
        {
            case WorkflowOutcomes.Approved:
                await ApproveAsync(db, row, transaction, now, cancellationToken).ConfigureAwait(false);
                break;
            case WorkflowOutcomes.Returned:
                row.ProposedAt = null; // what was proposed stays for the correction
                EmploymentApplier.Bump(row, now, actor.UserId);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                break;
            default:
                ProbationForms.ClearProposal(row);
                EmploymentApplier.Bump(row, now, actor.UserId);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private async Task SignFormAsync(HrmDbContext db, ProbationRecord row, bool approved, DateTimeOffset now, CancellationToken ct)
    {
        if (row.ReviewFormResponseId is not { } id)
        {
            return;
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.form_responses where id = {id} for update", ct).ConfigureAwait(false); // an answer HR is saving now is waited for, then counted
        if (await db.Set<FormResponse>().FirstOrDefaultAsync(r => r.Id == id && r.Status == "submitted", ct).ConfigureAwait(false) is not { } form)
        {
            return;
        }

        if (approved)
        {
            var version = await db.Set<FormVersion>().AsNoTracking().FirstAsync(v => v.Id == form.FormVersionId, ct).ConfigureAwait(false);
            if (FormRules.ParseSchema(version.Schema.RootElement).Schema is not { } schema || ProbationForms.HrPartOpen(schema, form))
            {
                throw new WorkflowException(SeparationErrors.ReviewFormHrOpen);
            }
        }
        else
        {
            form.SubmittedAt = null;
        }

        form.Status = approved ? "locked" : "draft";
        EmploymentApplier.Bump(form, now, actor.UserId);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private async Task ApproveAsync(HrmDbContext db, ProbationRecord row, DbTransaction transaction, DateTimeOffset now, CancellationToken ct)
    {
        var applier = new EmploymentApplier(db, services.GetRequiredService<ISettings>(), PolicyResolver.For(db, services));
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.employments where id = {row.EmploymentId} for update", ct).ConfigureAwait(false);
        var employment = await db.Set<Employment>().FirstAsync(e => e.Id == row.EmploymentId, ct).ConfigureAwait(false);
        var today = await applier.TodayAsync(row.CompanyId, now, ct).ConfigureAwait(false);
        switch (row.ProposedOutcome)
        {
            case "confirm":
                var (_, refused) = await EmploymentEventWriter.RecordAsync(db, applier, employment, "confirmation", "probation_completed", today < employment.JoiningDate ? employment.JoiningDate : today, row.ProposalComments, today, now, actor.UserId, ct).ConfigureAwait(false);
                if (refused is not null)
                {
                    throw new WorkflowException(refused);
                }

                break;
            case "extend":
                // This review is over: its proposal and its form are let go, and the next one begins without them (R-3701, R-3704). The signed form stays, by the probation it is about.
                row.ExtendedTo = row.ProposedExtensionTo;
                row.Status = "extended";
                ProbationForms.ClearProposal(row);
                row.ReviewFormResponseId = null;
                EmploymentApplier.Bump(row, now, actor.UserId);
                if (employment.UserRef is { } person && row.ExtendedTo is { } until)
                {
                    applier.RaiseFor(SeparationEvents.ProbationExtended, "hrm.probation_record", row.Id, now, actor.UserId, new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["company_id"] = row.CompanyId,
                        ["employee_user_id"] = person,
                        ["end_date"] = until.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                        ["link"] = "/me/profile",
                    });
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                break;
            default:
                row.Status = "not_confirmed";
                row.DecisionDate = today;
                EmploymentApplier.Bump(row, now, actor.UserId);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await StartTerminationAsync(db, applier, row, employment, transaction, today, now, ct).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>"Not confirm" starts a termination: last working day is the later of the probation's last day and today plus the notice of the policy (none: the probation's last day).</summary>
    private async Task StartTerminationAsync(HrmDbContext db, EmploymentApplier applier, ProbationRecord row, Employment employment, DbTransaction transaction, DateOnly today, DateTimeOffset now, CancellationToken ct)
    {
        if (employment.Status != "active")
        {
            return; // already leaving: nothing more to start
        }

        var policies = PolicyResolver.For(db, services);
        var resolution = await policies.ResolveAsync(employment.Id, SeparationRules.NoticePolicyType, today, ct).ConfigureAwait(false);
        var notice = SeparationRules.NoticeDays(SeparationRules.FirstMatch(resolution), SeparationRules.ServiceMonths(employment.ServiceStartDate, today)) ?? 0;
        var due = row.ExtendedTo ?? row.EndDate;
        var last = today.AddDays(notice) > due ? today.AddDays(notice) : due < today ? today : due;
        var (lifecycle, _) = SeparationLifecycles.On(db, services);
        var starter = new SeparationStarter(db, applier, lifecycle, services.GetRequiredService<IWorkflowService>(), services.GetRequiredService<ISettings>());
        await starter.StartAsync(new NewSeparation(employment, SeparationStatuses.Termination, today, SeparationRules.Plan(today, notice, last), last, null, ExitReason, row.ProposalComments, true, row.Id, today), transaction, now, actor.UserId, ct).ConfigureAwait(false);
    }
}
