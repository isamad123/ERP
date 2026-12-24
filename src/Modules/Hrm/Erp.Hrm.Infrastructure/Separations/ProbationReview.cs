using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Application.Separations;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Contracts.Separations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Leave;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Separations;

/// <summary>
/// The probation outcome (slice S1.25b Build item 8, ruling Q8; FR-HRM-ONB-12). At the end of a probation the line manager (or HR) proposes confirm, extend to a new last day, or not confirm,
/// with comments (a fixed outcome form until the form designer is attached, S1.48); HR signs the proposal off through the route of document type <c>hrm.probation_review</c> (the person
/// reviewed and the proposer never decide it: FR-XM-32). The extension may not run past the <c>probation</c> policy's longest extension (no policy limit: none). Nothing in the employment
/// changes before the sign-off.
/// </summary>
internal sealed class ProbationReviewService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IWorkflowService workflow,
    IPolicyResolver policies,
    EmploymentApplier applier) : IProbationReviewService
{
    private const int PageLimit = 200;
    private static readonly string[] OpenStatuses = ["in_progress", "extended"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(ProbationQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(SeparationPermissions.ProbationRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var q = await scope.ApplyAsync(db.Set<ProbationRecord>().AsNoTracking(), ProbationRecordAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        q = string.IsNullOrEmpty(query.Status) ? q.Where(p => OpenStatuses.Contains(p.Status)) : q.Where(p => p.Status == query.Status);
        if (query.Waiting)
        {
            q = q.Where(p => p.ProposedOutcome != null && p.WorkflowInstanceId != null && OpenStatuses.Contains(p.Status));
        }

        var total = await q.CountAsync(cancellationToken).ConfigureAwait(false);
        var pageSize = Math.Clamp(query.PageSize <= 0 ? 50 : query.PageSize, 1, PageLimit);
        var rows = await q.OrderBy(p => p.ExtendedTo ?? p.EndDate).ThenBy(p => p.Id).Skip((Math.Max(1, query.Page) - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken).ConfigureAwait(false);
        var employmentIds = rows.Select(r => r.EmploymentId).Distinct().ToList();
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => employmentIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, cancellationToken).ConfigureAwait(false);
        var personIds = employments.Values.Select(e => e.PersonId).Distinct().ToList();
        var names = await db.Set<Person>().AsNoTracking().Where(p => personIds.Contains(p.Id)).Select(p => new { p.Id, p.FirstName, p.MiddleName, p.LastName }).ToDictionaryAsync(p => p.Id, cancellationToken).ConfigureAwait(false);
        var items = rows.Select(p =>
        {
            var e = employments[p.EmploymentId];
            var name = names.TryGetValue(e.PersonId, out var n) ? string.Join(' ', new[] { n.FirstName, n.MiddleName, n.LastName }.Where(x => !string.IsNullOrWhiteSpace(x))) : null;
            return new ProbationView(p.Id, p.CompanyId, p.EmploymentId, e.EmployeeNo, name, p.StartDate, p.EndDate, p.ExtendedTo, p.ExtendedTo ?? p.EndDate, p.Status, p.DecisionDate, p.ProposedOutcome,
                p.ProposedExtensionTo, p.ProposalComments, p.ProposedAt, p.WorkflowInstanceId, p.ProposedOutcome is not null && p.WorkflowInstanceId is not null && OpenStatuses.Contains(p.Status), p.RowVersion);
        }).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new ProbationPage(items, total));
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
        if (employment.UserRef == actor.UserId)
        {
            return PeopleResult.Forbidden(SeparationErrors.OwnSeparation); // nobody proposes the outcome of their own probation (FR-XM-32)
        }

        if (!OpenStatuses.Contains(row.Status) || employment.Status is not ("active" or "on_notice"))
        {
            return PeopleResult.Conflict(SeparationErrors.ProbationNotWaiting);
        }

        if (row.ProposedOutcome is not null && row.WorkflowInstanceId is not null)
        {
            return PeopleResult.Conflict(SeparationErrors.ProbationWaiting);
        }

        if (request.RowVersion is { } version && version != row.RowVersion)
        {
            return PeopleResult.Conflict("errors.data.concurrency");
        }

        var now = clock.UtcNow;
        var today = await applier.TodayAsync(row.CompanyId, now, cancellationToken).ConfigureAwait(false);
        var resolution = await policies.ResolveAsync(employment.Id, ProbationPolicy.Type, row.StartDate, cancellationToken).ConfigureAwait(false);
        var errors = SeparationRules.CheckProposal(request, row.ExtendedTo ?? row.EndDate, ProbationPolicy.ExtensionMonthsMax(SeparationRules.FirstMatch(resolution)));
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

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

            var started = await workflow.StartAsync(new WorkflowStartRequest(SeparationEvents.ProbationDocumentType, row.Id, row.CompanyId, employment.UserRef is { } u ? [u] : [], values), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
            row.WorkflowInstanceId = started.InstanceId;
            applier.RaiseFor(SeparationEvents.ProbationProposed, "hrm.probation_record", row.Id, now, actor.UserId, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["probation_id"] = row.Id,
                ["company_id"] = row.CompanyId,
                ["employee_no"] = employment.EmployeeNo,
                ["outcome"] = request.Outcome,
                ["link"] = "/people/probations",
            });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            return PeopleResult.Conflict("errors.data.concurrency");
        }

        _ = today;
        return new PeopleResult(PeopleOutcome.Pending, Body: new { id = row.Id, outcome = row.ProposedOutcome, instanceId = row.WorkflowInstanceId, rowVersion = row.RowVersion });
    }
}

/// <summary>
/// The end of HR's sign-off of a probation proposal (document type <c>hrm.probation_review</c>, slice S1.25b; FR-HRM-ONB-12), on the deciding transaction. Approved: <b>confirm</b> records a confirmation
/// event (which closes the probation as confirmed), <b>extend</b> moves the probation's last day, <b>not confirm</b> closes it as not confirmed and starts a separation of kind termination on its own route.
/// Rejected or withdrawn: the proposal is cleared so a new one can be made. Returned: unchanged.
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
        if (row.ProposedOutcome is null || row.Status is not ("in_progress" or "extended"))
        {
            throw new WorkflowException(SeparationErrors.ProbationNotWaiting);
        }

        var now = clock.UtcNow;
        switch (outcome.Outcome)
        {
            case WorkflowOutcomes.Approved:
                await ApproveAsync(db, row, transaction, now, cancellationToken).ConfigureAwait(false);
                break;
            case WorkflowOutcomes.Returned:
                break;
            default:
                row.ProposedOutcome = null;
                row.ProposedExtensionTo = null;
                row.ProposalComments = null;
                row.ProposedBy = null;
                row.ProposedAt = null;
                row.WorkflowInstanceId = null;
                EmploymentApplier.Bump(row, now, actor.UserId);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                break;
        }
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
                row.ExtendedTo = row.ProposedExtensionTo;
                row.Status = "extended";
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
