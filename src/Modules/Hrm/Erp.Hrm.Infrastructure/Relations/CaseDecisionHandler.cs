using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Expenses;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Audit;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Erp.Kernel.Contracts.Workflow;

namespace Erp.Hrm.Infrastructure.Relations;

/// <summary>
/// The end of a case decision (document type <c>hrm.case_decision</c>, slice S1.72a Build item 5; FR-XM-28 to -32, R-1197), on the deciding transaction under the
/// case's row lock. Every approval of the round, and a return or rejection, must come from a declared member of role decider who is not a party and not an owner; a delegate who is not such a
/// member is refused (a case is seen by its members only, BR-14), so the decision is rolled back and stays with the decider. Each result is written to the case's
/// chain as a decision note before the case moves: approved, the case is decided with the proposed outcome; rejected, returned or cancelled, it is open again.
/// Nothing else is applied: a disciplinary action is never taken here (finding 6).
/// </summary>
/// <summary>The step keys of the route of <c>hrm.case_decision</c> (<c>workflow.json</c>).</summary>
internal static class CaseDecisionSteps
{
    public const string Decide = "decide";
    public const string Second = "second";
}

internal sealed class CaseDecisionHandler(IServiceProvider services, IClock clock) : IWorkflowOutcomeHandler
{
    public const string DeciderNotMember = "errors.hrm.case.decider_not_member";

    public string DocumentType => CaseNames.DecisionDocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await ExpenseOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var c = await db.Set<Case>().FromSqlInterpolated($"select * from hrm.cases where id = {outcome.DocumentId} for update")
            .FirstOrDefaultAsync(x => x.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.data.not_found");
        if (c.Status != CaseStatuses.DecisionPending || c.WorkflowInstanceId != outcome.InstanceId)
        {
            return; // decided meanwhile, or a request this case no longer waits for
        }

        var now = CaseChain.Micro(clock.UtcNow);
        if (outcome.Outcome != WorkflowOutcomes.Cancelled)
        {
            // Approving, returning and rejecting are decisions: only the deciders the proposal named, each on their own step, never through a delegate, each a
            // live declared decider on the team who is neither a party (by person) nor an owner (BR-14, FR-XM-32; review M3, M4, M5).
            var deciders = await CaseEvents.MembersAsync(db, c.Id, [CaseRoles.Decider], cancellationToken).ConfigureAwait(false);
            var owners = await CaseEvents.MembersAsync(db, c.Id, [CaseRoles.Owner], cancellationToken).ConfigureAwait(false);
            var partyUsers = await CaseParties.UsersAsync(db, c.ComplainantEmploymentId, c.RespondentEmploymentId, cancellationToken).ConfigureAwait(false);
            bool Allowed(Guid u) => deciders.Contains(u) && !owners.Contains(u) && !partyUsers.Contains(u);
            Guid? Named(string step) => step switch
            {
                CaseDecisionSteps.Decide => c.DeciderUserId,
                CaseDecisionSteps.Second => c.SecondDeciderUserId,
                _ => null,
            };

            var approvals = outcome.Approvals ?? [];
            if (outcome.ActingFor is not null
                || approvals.Any(a => a.ActingFor is not null || Named(a.StepKey) != a.ApprovedBy || !Allowed(a.ApprovedBy))
                || (outcome.DecidedBy != c.DeciderUserId && outcome.DecidedBy != c.SecondDeciderUserId)
                || !Allowed(outcome.DecidedBy))
            {
                throw new WorkflowException(DeciderNotMember);
            }

            // With a second step, two different people decide (R-1197, review M3; as PayApprovalRules.TwoDistinct).
            if (outcome.Outcome == WorkflowOutcomes.Approved && c.SecondDeciderUserId is { } second
                && (c.DeciderUserId == second || !approvals.Any(a => a.StepKey == CaseDecisionSteps.Second && a.ApprovedBy == second)
                    || !approvals.Any(a => a.StepKey == CaseDecisionSteps.Decide && a.ApprovedBy == c.DeciderUserId)))
            {
                throw new WorkflowException(DeciderNotMember);
            }

            // An appeal is decided by nobody who decided the case before (R-1294; review S1.72 part b H1), checked again here against every approver.
            if (c.AppealedAt is not null)
            {
                var earlierEnc = await services.GetRequiredService<IFieldEncryptorProvider>().GetAsync(cancellationToken).ConfigureAwait(false);
                var earlier = await CaseNoteRows.EarlierDecidersAsync(db, c, earlierEnc, cancellationToken).ConfigureAwait(false);
                if (earlier.Contains(outcome.DecidedBy) || approvals.Any(a => earlier.Contains(a.ApprovedBy)))
                {
                    throw new WorkflowException(CaseService.AppealDeciderInvalid);
                }
            }
        }

        var result = outcome.Outcome switch
        {
            WorkflowOutcomes.Approved => "approved",
            WorkflowOutcomes.Rejected => "rejected",
            WorkflowOutcomes.Returned => "returned",
            _ => "cancelled",
        };
        var enc = await services.GetRequiredService<IFieldEncryptorProvider>().GetAsync(cancellationToken).ConfigureAwait(false);
        // Everyone who approved a step of this request is kept with the decision (review S1.72 part b H1), so an appeal can exclude them all.
        var decidedBy = (outcome.Approvals ?? []).Select(a => a.ApprovedBy).Append(outcome.DecidedBy).Distinct().Select(u => u.ToString("D")).ToList();
        var body = JsonSerializer.Serialize(new
        {
            result, outcome = c.ProposedOutcome, comment = string.IsNullOrWhiteSpace(outcome.Comment) ? null : outcome.Comment.Trim(), actingFor = outcome.ActingFor,
            deciders = decidedBy,
        }, JsonSerializerOptions.Web);
        var decision = await CaseNoteRows.AppendAsync(db, c, CaseNoteKinds.Decision, body, outcome.DecidedBy, null, [], enc, now, cancellationToken).ConfigureAwait(false);

        // The note trigger moved the head; reload the row so the status change below keeps it.
        await db.Entry(c).ReloadAsync(cancellationToken).ConfigureAwait(false);
        if (result == "approved")
        {
            c.Status = CaseStatuses.Decided;
            c.Outcome = c.ProposedOutcome;
            c.DecidedAt = now;
            c.DecidedBy = outcome.DecidedBy;
        }
        else
        {
            c.Status = CaseStatuses.Open;
            c.ProposedOutcome = null;
            c.ProposalNoteId = null;
            c.DeciderUserId = null;
            c.SecondDeciderUserId = null;
            if (result != "returned")
            {
                c.WorkflowInstanceId = null; // a returned request stays named, so the next proposal closes it and opens a new one
            }
        }

        EmploymentApplier.Bump(c, now, outcome.DecidedBy);
        if (result == "approved")
        {
            CaseEvents.Raise(db, CaseNames.DecidedEvent, c, now, outcome.DecidedBy); // ids, number and status only, never the outcome code (review L7)

            // S1.72b (Build item 8, finding 6): an outcome whose type names a disciplinary action proposes it to the case's owners; nothing is applied here or anywhere
            // by the case: the owner starts it in the existing flow (letter, separation, employment event) or dismisses it.
            var type = await db.Set<CaseType>().AsNoTracking().FirstAsync(t => t.Id == c.TypeId, cancellationToken).ConfigureAwait(false);
            if (CaseTypeRows.Config(type).Outcomes.FirstOrDefault(o => o.Code == c.Outcome)?.Action is { } action)
            {
                db.Add(new CaseAction
                {
                    Id = Guid.CreateVersion7(now),
                    CompanyId = c.CompanyId,
                    CaseId = c.Id,
                    DecisionNoteId = decision.Id,
                    Outcome = c.Outcome!,
                    Action = action,
                    EmploymentId = c.RespondentEmploymentId,
                    Status = CaseActions.Proposed,
                    CreatedAt = now,
                    CreatedBy = outcome.DecidedBy,
                    UpdatedAt = now,
                    UpdatedBy = outcome.DecidedBy,
                });
            }
        }

        var members = await CaseEvents.MembersAsync(db, c.Id, CaseRoles.Notified, cancellationToken).ConfigureAwait(false);
        CaseEvents.Notify(db, CaseNames.AttentionEvent, c, members, now, outcome.DecidedBy);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The files of a case (owner type <c>hrm.cases</c>; Build item 3): read by whoever may read the case, written by its writing members while it is not closed or
/// withdrawn. Every file is sensitive, so every download is in the access log; a file a note carries is put on legal hold, so it can never be deleted.
/// </summary>
internal sealed class CaseFileOwner(HrmDbContext db, IServiceProvider services) : IAttachmentOwner, ISensitiveFilesOwner
{
    public string OwnerType => CaseNames.OwnerType;

    public bool FilesAreSensitive => true;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var c = await db.Set<Case>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (c is null)
        {
            return null;
        }

        var cases = (CaseService)services.GetRequiredService<ICaseService>();
        var access = await cases.AccessAsync(c, cancellationToken).ConfigureAwait(false);
        if (!access.MayRead)
        {
            return null; // as "not found": a case's existence is never revealed
        }

        var canWrite = access.MayWrite && c.Status is not (CaseStatuses.Closed or CaseStatuses.Withdrawn);
        return new AttachmentOwnerAccess(c.CompanyId, true, canWrite, true);
    }
}

/// <summary>
/// The job <c>hrm.case_chain_verify</c> (daily; Build item 3, R-1194): works out every case's chain again and compares it with the case's head. A broken chain is
/// recorded as a security event and its owners and member auditors get the neutral notice; nothing is changed.
/// </summary>
internal sealed class CaseChainVerifyJob(IClock clock) : IJobHandler
{
    public const string JobCode = "hrm.case_chain_verify";

    public string Code => JobCode;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new Documents.DocumentJobContext(job, clock);
        var (reader, _) = context.OpenReader();
        List<Guid> ids;
        await using (reader)
        {
            ids = await reader.Set<Case>().AsNoTracking().OrderBy(c => c.Id).Select(c => c.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        var broken = 0;
        foreach (var chunk in ids.Chunk(Documents.DocumentJobContext.Chunk))
        {
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                var (db, _) = context.Open(connection);
                await using var __ = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var events = job.Services.GetRequiredService<IAuditEvents>();
                var enc = await job.Services.GetRequiredService<IFieldEncryptorProvider>().GetAsync(ct).ConfigureAwait(false);
                foreach (var id in chunk)
                {
                    var c = await db.Set<Case>().AsNoTracking().FirstAsync(x => x.Id == id, ct).ConfigureAwait(false);
                    var result = await CaseNoteRows.VerifyAsync(db, c, enc, ct).ConfigureAwait(false);
                    if (result.Intact)
                    {
                        continue;
                    }

                    broken++;
                    await events.RecordAsync(CaseNames.ChainBrokenEvent, CaseNames.AggregateType, c.Id,
                        new { case_no = c.CaseNo, problem = result.Problem, first_broken_seq = result.FirstBrokenSeq, notes = result.Notes }, transaction, ct).ConfigureAwait(false);
                    var told = await CaseEvents.MembersAsync(db, c.Id, [CaseRoles.Owner, CaseRoles.Auditor], ct).ConfigureAwait(false);
                    CaseEvents.Notify(db, CaseNames.AttentionEvent, c, told, context.Now, context.Actor, includeActor: true);
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }, null, null, cancellationToken).ConfigureAwait(false);
        }

        await job.LogAsync(broken == 0 ? "info" : "error", $"cases checked: {ids.Count}; broken chains: {broken}", cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The job <c>hrm.case_deadlines</c> (hourly; Build item 4, R-1196): a working case whose current stage's deadline has passed is announced once to its owners and
/// committee members (<c>stage_warned_at</c>); nothing else changes and no outcome is ever applied.
/// </summary>
internal sealed class CaseDeadlineJob(IClock clock) : IJobHandler
{
    public const string JobCode = "hrm.case_deadlines";

    public string Code => JobCode;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new Documents.DocumentJobContext(job, clock);
        var warned = 0;
        var read = Documents.DocumentJobContext.Chunk;
        while (read == Documents.DocumentJobContext.Chunk)
        {
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                var (db, _) = context.Open(connection);
                await using var __ = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var now = context.Now;
                var due = await db.Set<Case>().FromSqlInterpolated($"select * from hrm.cases where status in ('open', 'decision_pending') and stage_due_at <= {now} and stage_warned_at is null order by id limit {Documents.DocumentJobContext.Chunk} for update skip locked")
                    .ToListAsync(ct).ConfigureAwait(false);
                read = due.Count;
                foreach (var c in due)
                {
                    c.StageWarnedAt = CaseChain.Micro(now);
                    EmploymentApplier.Bump(c, now, context.Actor);
                    var told = await CaseEvents.MembersAsync(db, c.Id, [CaseRoles.Owner, CaseRoles.Committee], ct).ConfigureAwait(false);
                    CaseEvents.Notify(db, CaseNames.DeadlineEvent, c, told, now, context.Actor, includeActor: true);
                    warned++;
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }, null, null, cancellationToken).ConfigureAwait(false);
        }

        await job.LogAsync("info", $"case deadlines announced: {warned}", cancellationToken).ConfigureAwait(false);
    }
}
