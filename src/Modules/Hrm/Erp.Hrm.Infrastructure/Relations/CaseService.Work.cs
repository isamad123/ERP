using System.Text.Json;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Relations;

/// <summary>The writes of a case (Build items 1, 3, 4 and 5): notes and addenda, the team, stage moves, the decision proposal, withdrawal, closing and verification.</summary>
internal sealed partial class CaseService
{
    public const string KindInvalid = "errors.hrm.case.note_kind_invalid";
    public const string TextInvalid = "errors.hrm.case.note_text_invalid";

    /// <summary>A typed note in the shape of an entry the system writes itself (review S1.72 part e M2).</summary>
    public const string TextReserved = "errors.hrm.case.note_reserved";
    public const string CorrectsInvalid = "errors.hrm.case.corrects_invalid";
    public const string FilesInvalid = "errors.hrm.case.files_invalid";
    public const string MemberInvalid = "errors.hrm.case.member_invalid";
    public const string RoleInvalid = "errors.hrm.case.role_invalid";
    public const string MemberDuplicate = "errors.hrm.case.member_duplicate";
    public const string LastOwner = "errors.hrm.case.last_owner";
    public const string DeciderInUse = "errors.hrm.case.decider_in_use";
    public const string StageInvalid = "errors.hrm.case.stage_invalid";
    public const string ReasonRequired = "errors.hrm.case.reason_required";
    public const string OutcomeInvalid = "errors.hrm.case.outcome_invalid";
    public const string DeciderInvalid = "errors.hrm.case.decider_invalid";
    public const string SecondDeciderInvalid = "errors.hrm.case.second_decider_invalid";
    public const string NotDecided = "errors.hrm.case.not_decided";
    public const string AppealDeciderInvalid = "errors.hrm.case.appeal_decider_invalid";
    public const string AppealedNoWithdraw = "errors.hrm.case.appealed_no_withdraw";

    /// <summary>The neutral reference of a sensitive case in a workflow title: eight characters of its id, which say nothing to someone who is not on its team.</summary>
    internal static string NeutralReference(Case c) => "#" + c.Id.ToString("N")[^8..];

    public const int MaxFiles = 20;

    /// <summary>The reason a note's files are put on legal hold (released only by the legal-hold permission, never by this module).</summary>
    public static string HoldReason(Guid caseId) => "hrm.cases:" + caseId.ToString("D");

    public async Task<PeopleResult> AddNoteAsync(Guid id, CaseNoteWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var kind = write.Kind ?? CaseNoteKinds.Note;
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (kind is not (CaseNoteKinds.Note or CaseNoteKinds.Addendum))
        {
            errors["kind"] = [KindInvalid];
        }

        var text = write.Text?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > MaxText)
        {
            errors["text"] = [TextInvalid];
        }
        else if (CaseNoteKinds.ImitatesSystemEntry(text))
        {
            errors["text"] = [TextReserved];
        }

        if ((kind == CaseNoteKinds.Addendum) != (write.CorrectsNoteId is not null))
        {
            errors["correctsNoteId"] = [CorrectsInvalid];
        }

        var fileIds = (write.FileIds ?? []).Distinct().ToList();
        if (fileIds.Count > MaxFiles)
        {
            errors["fileIds"] = [FilesInvalid];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await InCaseAsync(id, async (access, tx, ct) =>
        {
            if (!access.MayWrite)
            {
                return PeopleResult.Forbidden(ReadOnly);
            }

            var c = access.Case;
            if (c.PurgedAt is not null)
            {
                return PeopleResult.Invalid(Purged); // S1.72b: a purged case takes no note, not even an addendum
            }

            if (kind == CaseNoteKinds.Note && !CaseStatuses.Working.Contains(c.Status))
            {
                return PeopleResult.Invalid(NotOpen); // a decided, closed or withdrawn case takes only addenda (FR-XM-05)
            }

            if (write.CorrectsNoteId is { } corrected && !await db.Set<CaseNote>().AnyAsync(n => n.Id == corrected && n.CaseId == c.Id, ct).ConfigureAwait(false))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["correctsNoteId"] = [CorrectsInvalid] });
            }

            if (fileIds.Count > 0)
            {
                var current = await files.CurrentDetailsAsync(CaseNames.OwnerType, c.Id, tx.GetDbTransaction(), ct).ConfigureAwait(false);
                if (fileIds.Any(f => current.FirstOrDefault(x => x.Id == f) is not { Status: FileStatuses.Clean }))
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["fileIds"] = [FilesInvalid] }); // only clean files of the case (scanned)
                }

                await files.HoldAsync(fileIds, HoldReason(c.Id), tx.GetDbTransaction(), ct).ConfigureAwait(false);
            }

            var enc = await keys.GetAsync(ct).ConfigureAwait(false);
            var now = CaseChain.Micro(clock.UtcNow);
            var note = await CaseNoteRows.AppendAsync(db, c, kind, text!, actor.UserId, write.CorrectsNoteId, fileIds, enc, now, ct).ConfigureAwait(false);
            var others = await CaseEvents.MembersAsync(db, c.Id, CaseRoles.Notified, ct).ConfigureAwait(false);
            CaseEvents.Notify(db, CaseNames.AttentionEvent, c, others, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { id = note.Id, seq = note.Seq, kind = note.Kind, capturedAt = note.CapturedAt, hash = Convert.ToHexStringLower(note.Hash) });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> AddMemberAsync(Guid id, CaseMemberWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (write.UserId is not { } user || user == Guid.Empty)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["userId"] = ["errors.data.required"] });
        }

        if (write.Role is not { } role || !CaseRoles.All.Contains(role))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["role"] = [RoleInvalid] });
        }

        return await InCaseAsync(id, async (access, tx, ct) =>
        {
            if (!access.IsOwner)
            {
                return PeopleResult.Forbidden(OwnerOnly);
            }

            var c = access.Case;
            if (c.Status is CaseStatuses.Closed or CaseStatuses.Withdrawn)
            {
                return PeopleResult.Invalid(NotOpen);
            }

            if (await conflicts.RefusalAsync(c, user, ct).ConfigureAwait(false) is { } conflict)
            {
                // Nobody sits on a case they are a party to; S1.72b (R-1293): nor one they declared a conflict on, nor a sensitive case of their own team member.
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["userId"] = [conflict] });
            }

            if (!(await KnownUsersAsync([user], ct).ConfigureAwait(false)).Contains(user))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["userId"] = [MemberInvalid] });
            }

            if (await db.Set<CaseMember>().AnyAsync(m => m.CaseId == c.Id && m.UserId == user && m.Role == role && m.RemovedAt == null, ct).ConfigureAwait(false))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["userId"] = [MemberDuplicate] });
            }

            var now = CaseChain.Micro(clock.UtcNow);
            var member = await MemberAsync(c, user, role, now, null, ct).ConfigureAwait(false);
            db.Add(member);
            CaseEvents.Notify(db, CaseNames.AttentionEvent, c, [user], now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { id = member.Id, userId = user, role, declared = false });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> RemoveMemberAsync(Guid id, Guid memberId, CaseReason reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reason);
        if (string.IsNullOrWhiteSpace(reason.Reason))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [ReasonRequired] });
        }

        return await InCaseAsync(id, async (access, tx, ct) =>
        {
            if (!access.IsOwner)
            {
                return PeopleResult.Forbidden(OwnerOnly);
            }

            var c = access.Case;
            var member = await db.Set<CaseMember>().FirstOrDefaultAsync(m => m.Id == memberId && m.CaseId == c.Id && m.RemovedAt == null, ct).ConfigureAwait(false);
            if (member is null)
            {
                return PeopleResult.NotFound;
            }

            if (member.Role == CaseRoles.Owner
                && !await db.Set<CaseMember>().AnyAsync(m => m.CaseId == c.Id && m.Id != member.Id && m.Role == CaseRoles.Owner && m.RemovedAt == null && m.DeclaredNoConflictAt != null, ct).ConfigureAwait(false))
            {
                return PeopleResult.Invalid(LastOwner); // a case always has a declared owner: add the new one first
            }

            if (c.Status == CaseStatuses.DecisionPending && member.Role == CaseRoles.Decider && (member.UserId == c.DeciderUserId || member.UserId == c.SecondDeciderUserId))
            {
                return PeopleResult.Invalid(DeciderInUse);
            }

            var now = CaseChain.Micro(clock.UtcNow);
            member.RemovedAt = now;
            member.RemovedBy = actor.UserId;
            member.RemovedReason = reason.Reason!.Trim();
            EmploymentApplier.Bump(member, now, actor.UserId);
            if (member.Role == CaseRoles.Owner && member.UserId == c.OwnerUserId)
            {
                // The case's named owner moves to the earliest remaining declared owner.
                c.OwnerUserId = await db.Set<CaseMember>().Where(m => m.CaseId == c.Id && m.Id != member.Id && m.Role == CaseRoles.Owner && m.RemovedAt == null && m.DeclaredNoConflictAt != null)
                    .OrderBy(m => m.AddedAt).Select(m => m.UserId).FirstAsync(ct).ConfigureAwait(false);
                EmploymentApplier.Bump(c, now, actor.UserId);
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = member.Id, removedAt = member.RemovedAt });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> MoveStageAsync(Guid id, CaseStageMove move, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(move);
        return await InCaseAsync(id, async (access, tx, ct) =>
        {
            if (!access.IsOwner)
            {
                return PeopleResult.Forbidden(OwnerOnly);
            }

            var c = access.Case;
            if (c.Status != CaseStatuses.Open)
            {
                return PeopleResult.Invalid(NotOpen);
            }

            if (move.RowVersion is { } v && v != c.RowVersion)
            {
                return PeopleResult.Conflict(Stale, new Dictionary<string, object?> { ["rowVersion"] = c.RowVersion, ["stage"] = c.Stage });
            }

            var config = CaseTypeRows.Config(await db.Set<CaseType>().AsNoTracking().FirstAsync(t => t.Id == c.TypeId, ct).ConfigureAwait(false));
            var next = config.After(c.Stage);
            var to = move.To is { } named ? config.Stage(named) : next;
            if (to is null || to.Code == c.Stage)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["to"] = [StageInvalid] });
            }

            if (to.Code != next?.Code && string.IsNullOrWhiteSpace(move.Reason))
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [ReasonRequired] }); // skipping or going back says why
            }

            var now = CaseChain.Micro(clock.UtcNow);
            var from = c.Stage;
            c.Stage = to.Code;
            c.StageEnteredAt = now;
            c.StageDueAt = await calendar.DueAtAsync(c.CompanyId, now, to, ct).ConfigureAwait(false);
            c.StageWarnedAt = null;
            EmploymentApplier.Bump(c, now, actor.UserId);
            db.Add(StageRow(c, from, to.Code, move.Reason, c.StageDueAt, now));
            var members = await CaseEvents.MembersAsync(db, c.Id, CaseRoles.Notified, ct).ConfigureAwait(false);
            CaseEvents.Notify(db, CaseNames.AttentionEvent, c, members, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = c.Id, stage = c.Stage, stageDueAt = c.StageDueAt, rowVersion = c.RowVersion });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ProposeDecisionAsync(Guid id, CaseDecisionProposal proposal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        var reasons = proposal.Reasons?.Trim();
        if (string.IsNullOrEmpty(reasons) || reasons.Length > MaxText)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reasons"] = [TextInvalid] });
        }

        return await InCaseAsync(id, async (access, tx, ct) =>
        {
            if (!access.IsOwner)
            {
                return PeopleResult.Forbidden(OwnerOnly);
            }

            var c = access.Case;
            if (c.Status != CaseStatuses.Open)
            {
                return PeopleResult.Invalid(NotOpen);
            }

            if (proposal.RowVersion is { } v && v != c.RowVersion)
            {
                return PeopleResult.Conflict(Stale, new Dictionary<string, object?> { ["rowVersion"] = c.RowVersion });
            }

            var config = CaseTypeRows.Config(await db.Set<CaseType>().AsNoTracking().FirstAsync(t => t.Id == c.TypeId, ct).ConfigureAwait(false));
            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            if (proposal.Outcome is null || config.Outcomes.All(o => o.Code != proposal.Outcome))
            {
                errors["outcome"] = [OutcomeInvalid];
            }

            // The deciders are declared members of role decider, never the owner who proposes and never a party (FR-XM-32 as the slice applies it).
            var owners = await CaseEvents.MembersAsync(db, c.Id, [CaseRoles.Owner], ct).ConfigureAwait(false);
            var deciders = await CaseEvents.MembersAsync(db, c.Id, [CaseRoles.Decider], ct).ConfigureAwait(false);
            // The HR person who opened the case is a subject too (review L2), so they never decide it either.
            Guid? opener = c.Source == "hr" ? c.OpenedBy : null;
            // S1.72b (Build item 8, ERL-02): an appeal has deciders of its own: nobody who decided the case before (any approver of any step of the decision before
            // the appeal, review S1.72 part b H1) decides the appeal; the handler checks it again.
            var earlier = await CaseNoteRows.EarlierDecidersAsync(db, c, await keys.GetAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            if (proposal.DeciderUserId is not { } decider || !deciders.Contains(decider) || owners.Contains(decider) || decider == actor.UserId || decider == opener)
            {
                errors["deciderUserId"] = [DeciderInvalid];
            }
            else if (earlier.Contains(decider))
            {
                errors["deciderUserId"] = [AppealDeciderInvalid];
            }

            if (config.Routing.SecondStep
                ? proposal.SecondDeciderUserId is not { } second || !deciders.Contains(second) || owners.Contains(second) || second == actor.UserId || second == proposal.DeciderUserId
                    || second == opener || earlier.Contains(second)
                : proposal.SecondDeciderUserId is not null)
            {
                errors["secondDeciderUserId"] = [SecondDeciderInvalid];
            }

            if (errors.Count > 0)
            {
                return PeopleResult.Fields(errors);
            }

            var enc = await keys.GetAsync(ct).ConfigureAwait(false);
            var now = CaseChain.Micro(clock.UtcNow);
            var body = JsonSerializer.Serialize(new { outcome = proposal.Outcome, reasons }, JsonSerializerOptions.Web);
            var note = await CaseNoteRows.AppendAsync(db, c, CaseNoteKinds.Proposal, body, actor.UserId, null, [], enc, now, ct).ConfigureAwait(false);

            // Subjects never decide: every owner and the HR person who opened it (review L2). The parties are not named to the engine at all (review H1): the
            // route names only the deciders, and the handler refuses a party by person.
            var subjects = new HashSet<Guid>(owners);
            if (opener is { } hrOpener)
            {
                subjects.Add(hrOpener);
            }

            subjects.Remove(actor.UserId); // the requester is excluded by the engine already
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["company"] = JsonSerializer.SerializeToElement(c.CompanyId.ToString()),
                // S1.72b (Build item 9): a sensitive case's request is titled by a neutral reference, never its number, since the monitor shows titles (R-1209).
                ["case_no"] = JsonSerializer.SerializeToElement(c.Confidentiality == CaseLevels.Sensitive ? NeutralReference(c) : c.CaseNo),
                ["decider"] = JsonSerializer.SerializeToElement(proposal.DeciderUserId!.Value.ToString()),
                ["second_step"] = JsonSerializer.SerializeToElement(config.Routing.SecondStep),
            };
            if (proposal.SecondDeciderUserId is { } secondDecider)
            {
                values["second_decider"] = JsonSerializer.SerializeToElement(secondDecider.ToString());
            }

            var start = new WorkflowStartRequest(CaseNames.DecisionDocumentType, c.Id, c.CompanyId, [.. subjects], values);
            WorkflowStarted started;
            try
            {
                // A returned proposal's request is closed and a new one opened with today's subjects (S1.67a's restart; R-1197).
                started = c.WorkflowInstanceId is not null
                    ? await restart.RestartReturnedAsync(start, "case decision proposed again", tx.GetDbTransaction(), ct).ConfigureAwait(false)
                    : await workflow.StartAsync(start, tx.GetDbTransaction(), ct).ConfigureAwait(false);
            }
            catch (WorkflowException e)
            {
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                return PeopleResult.Invalid(e.ErrorKey);
            }

            c.ProposedOutcome = proposal.Outcome;
            c.ProposalNoteId = note.Id;
            c.DeciderUserId = proposal.DeciderUserId;
            c.SecondDeciderUserId = proposal.SecondDeciderUserId;
            c.WorkflowInstanceId = started.InstanceId;
            c.Status = CaseStatuses.DecisionPending;
            EmploymentApplier.Bump(c, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = c.Id, status = c.Status, workflowInstanceId = started.InstanceId, proposalNoteId = note.Id, rowVersion = c.RowVersion });
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> WithdrawAsync(Guid id, CaseReason reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reason);
        if (string.IsNullOrWhiteSpace(reason.Reason))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [ReasonRequired] });
        }

        return await EndAsync(id, reason, CaseStatuses.Open, CaseStatuses.Withdrawn, NotOpen, cancellationToken).ConfigureAwait(false);
    }

    public Task<PeopleResult> CloseAsync(Guid id, CaseReason reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reason);
        return EndAsync(id, reason, CaseStatuses.Decided, CaseStatuses.Closed, NotDecided, cancellationToken);
    }

    private Task<PeopleResult> EndAsync(Guid id, CaseReason reason, string from, string to, string wrongStatus, CancellationToken cancellationToken) =>
        InCaseAsync(id, async (access, tx, ct) =>
        {
            if (!access.IsOwner)
            {
                return PeopleResult.Forbidden(OwnerOnly);
            }

            var c = access.Case;
            if (c.Status != from)
            {
                return PeopleResult.Invalid(wrongStatus);
            }

            if (to == CaseStatuses.Withdrawn && c.AppealedAt is not null)
            {
                return PeopleResult.Invalid(AppealedNoWithdraw); // an appeal is decided, never withdrawn with the first decision's outcome (review S1.72 part b L6)
            }

            if (reason.RowVersion is { } v && v != c.RowVersion)
            {
                return PeopleResult.Conflict(Stale, new Dictionary<string, object?> { ["rowVersion"] = c.RowVersion });
            }

            var now = CaseChain.Micro(clock.UtcNow);
            c.Status = to;
            c.ClosedAt = now;
            c.ClosedBy = actor.UserId;
            c.CloseReason = string.IsNullOrWhiteSpace(reason.Reason) ? null : reason.Reason.Trim();
            EmploymentApplier.Bump(c, now, actor.UserId);
            CaseEvents.Raise(db, CaseNames.ClosedEvent, c, now, actor.UserId);
            var members = await CaseEvents.MembersAsync(db, c.Id, CaseRoles.Notified, ct).ConfigureAwait(false);
            CaseEvents.Notify(db, CaseNames.AttentionEvent, c, members, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { id = c.Id, status = c.Status, closedAt = c.ClosedAt, rowVersion = c.RowVersion });
        }, cancellationToken);

    public async Task<PeopleResult> VerifyAsync(Guid id, CancellationToken cancellationToken)
    {
        if (await ReadableAsync(id, cancellationToken).ConfigureAwait(false) is not { } access)
        {
            return PeopleResult.NotFound;
        }

        // An owner, the designated auditor, or a team member of role auditor (review L3: the daily job tells them of a break).
        if (!access.IsOwner && !access.Auditor && !access.Roles.Contains(CaseRoles.Auditor))
        {
            return PeopleResult.Forbidden(OwnerOnly);
        }

        var result = await CaseNoteRows.VerifyAsync(db, access.Case, await keys.GetAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        if (!result.Intact)
        {
            await CaseChainRecording.RecordAsync(db, auditEvents, access.Case, result, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { caseId = id, intact = result.Intact, notes = result.Notes, firstBrokenSeq = result.FirstBrokenSeq, problem = result.Problem, findings = result.Findings });
    }

    /// <summary>Runs a write in one transaction with the case row locked first; a caller who may not read the case gets "not found".</summary>
    private async Task<PeopleResult> InCaseAsync(Guid id, Func<CaseAccessFacts, IDbContextTransaction, CancellationToken, Task<PeopleResult>> work, CancellationToken ct)
    {
        PeopleResult? answer = null;
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await HrmTransactions.BeginAsync(db, ct).ConfigureAwait(false);
            if (await LockAsync(id, ct).ConfigureAwait(false) is not { } access)
            {
                answer = PeopleResult.NotFound;
                return;
            }

            try
            {
                answer = await work(access, tx, ct).ConfigureAwait(false);
            }
            catch (DbUpdateException e) when (e.InnerException is PostgresException { ConstraintName: "ck_case_members_party" })
            {
                answer = PeopleResult.Fields(new Dictionary<string, string[]> { ["userId"] = [PartyMember] });
            }
            catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "uq_case_members_case_id_user_id_role" })
            {
                answer = PeopleResult.Fields(new Dictionary<string, string[]> { ["userId"] = [MemberDuplicate] }); // review L4: only the membership's own constraint
            }

            if (answer.Outcome is PeopleOutcome.Done or PeopleOutcome.Created or PeopleOutcome.Pending) // Pending: a recorded request that waits for a second person (review M5)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
        return answer!;
    }
}

/// <summary>Records a broken chain as a security event (Build item 3), with numbers and kinds only.</summary>
internal static class CaseChainRecording
{
    public static async Task RecordAsync(HrmDbContext db, Erp.Kernel.Contracts.Audit.IAuditEvents events, Case c, CaseChainResult result, CancellationToken ct)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await events.RecordAsync(CaseNames.ChainBrokenEvent, CaseNames.AggregateType, c.Id,
                new { case_no = c.CaseNo, problem = result.Problem, first_broken_seq = result.FirstBrokenSeq, notes = result.Notes }, tx.GetDbTransaction(), ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }
}
