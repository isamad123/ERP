using System.Data.Common;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Stages;

/// <summary>
/// The end of the approval of a payroll run (document type <c>hrm.pay_run</c>, slice S1.38a Build items 4 and 5; FR-HRM-PAY-13, BR-10, FR-XM-32), on the deciding
/// transaction. Approved, on the last approval: the run must still be in review with the results it was reviewed with (fingerprint), no employee may have a
/// negative net or another open blocking flag (BR-10), nobody who prepared the run may be among the approvers, and when the review found that two approvers are
/// needed the approvals must come from two different people; otherwise the decision is refused and rolled back (the task stays open for somebody else, never
/// approved by time). Then <c>in_review</c> becomes <c>approved</c> and <c>hrm.pay_run.approved</c> is published. Returned: the run goes back to
/// <c>calculated</c> for changes (its approval cleared; the returned request stays with its requester, who resubmits it at the next review or withdraws it).
/// Rejected or withdrawn: back to <c>calculated</c> and the request is let go.
/// </summary>
internal sealed class PayRunApprovalHandler(IServiceProvider services, IClock clock) : IWorkflowOutcomeHandler
{
    public const string NotInReview = "errors.hrm.pay.run.not_in_review";
    public const string ChangedSinceReview = "errors.hrm.pay.run.changed_since_review";
    public const string NegativeNet = "errors.hrm.pay.run.negative_net";
    public const string BlockingOpen = "errors.hrm.pay.run.blocking_flags";
    public const string SecondApprover = "errors.hrm.pay.run.second_approver_required";
    public const string PreparerApproved = "errors.hrm.pay.run.preparer_approves";

    public string DocumentType => PayRunEvents.ApprovalDocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_runs where id = {outcome.DocumentId} for update", cancellationToken).ConfigureAwait(false);
        var run = await db.Set<PayRun>().FirstOrDefaultAsync(r => r.Id == outcome.DocumentId && r.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.data.not_found");
        var now = clock.UtcNow;
        var by = outcome.DecidedBy;
        var facts = new Dictionary<string, object?> { ["instanceId"] = outcome.InstanceId, ["actingFor"] = outcome.ActingFor, ["comment"] = outcome.Comment };
        if (outcome.Outcome != WorkflowOutcomes.Approved)
        {
            var stage = outcome.Outcome switch
            {
                WorkflowOutcomes.Returned => "review_returned",
                WorkflowOutcomes.Rejected => "review_rejected",
                _ => "review_withdrawn",
            };
            if (run.Status == "in_review" && run.WorkflowInstanceId == outcome.InstanceId)
            {
                run.Status = "calculated";
            }
            else if (outcome.Outcome == WorkflowOutcomes.Returned || run.WorkflowInstanceId != outcome.InstanceId)
            {
                return; // a request the run no longer waits for (nothing to undo)
            }

            // A returned request stays open with its requester (resubmitted at the next review); a rejected or withdrawn one is let go.
            run.WorkflowInstanceId = outcome.Outcome == WorkflowOutcomes.Returned ? outcome.InstanceId : null;
            run.StageLog = PayCalculator.Stage(run.StageLog, stage, now, by, facts);
            EmploymentApplier.Bump(run, now, by);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await PayRunStageService.MirrorAsync(db, run, now, by, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (run.Status != "in_review" || run.WorkflowInstanceId != outcome.InstanceId)
        {
            throw new WorkflowException(NotInReview);
        }

        var review = PayRunStageService.LastEntry(run.StageLog, "in_review") ?? throw new WorkflowException(NotInReview);
        var reviewed = (review["document"] as JsonObject)?["resultsFingerprint"]?.GetValue<string>();
        if (reviewed is null || reviewed != await PayRunStageService.FingerprintAsync(db, run.Id, cancellationToken).ConfigureAwait(false))
        {
            throw new WorkflowException(ChangedSinceReview);
        }

        // BR-10: no approved run has a negative net; and no blocking flag is open (validation passed, nothing changed since).
        if (await db.Set<PayResult>().AsNoTracking().AnyAsync(r => r.PayRunId == run.Id && r.Net < 0m, cancellationToken).ConfigureAwait(false))
        {
            throw new WorkflowException(NegativeNet);
        }

        var flags = await db.Set<PayRunEmployee>().AsNoTracking().Where(e => e.PayRunId == run.Id && e.Status != "excluded" && e.Status != "held")
            .Select(e => e.ValidationFlags).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (flags.Any(f => PayFlags.Open(f).Any(PayFlags.Stops)))
        {
            throw new WorkflowException(BlockingOpen);
        }

        // FR-XM-32: nobody who prepared the run approves it (the engine already excludes them; this holds for a route a customer changed too).
        var approvals = (outcome.Approvals ?? []).Select(a => (a.ApprovedBy, a.ActingFor)).ToList();
        // The requester (who sent it for review) and the people the request is about: preparers and whoever keyed a one-time input it pays (review S1.38a finding 6).
        var preparers = (await PayRunStageService.SubjectsAsync(db, run, cancellationToken).ConfigureAwait(false)).ToHashSet();
        if (Guid.TryParse(review["by"]?.GetValue<string>(), out var requester))
        {
            preparers.Add(requester);
        }

        if (approvals.Count == 0 || approvals.Any(a => preparers.Contains(a.ApprovedBy) || (a.ActingFor is { } f && preparers.Contains(f))))
        {
            throw new WorkflowException(PreparerApproved);
        }

        // One person by whatever account (R-3954): every account is replaced by one that stands for the person.
        var person = new Dictionary<Guid, Guid>();
        foreach (var user in approvals.SelectMany(a => a.ActingFor is { } f ? new[] { a.ApprovedBy, f } : [a.ApprovedBy]).Distinct())
        {
            person[user] = (await Access.OwnRows.SignInsOfAsync(db, user, cancellationToken).ConfigureAwait(false)).Min();
        }

        // FR-HRM-PAY-13: above the threshold two different people approve (one person approving two steps is one approval).
        var dual = review["dualApproval"]?.GetValue<bool>() == true;
        if (dual && !PayApprovalRules.TwoDistinct([.. approvals.Select(a => (person[a.ApprovedBy], a.ActingFor is { } f ? person[f] : (Guid?)null))]))
        {
            throw new WorkflowException(SecondApprover);
        }

        var approvers = approvals.SelectMany(a => a.ActingFor is { } f ? new[] { a.ApprovedBy, f } : [a.ApprovedBy]).Distinct().ToList();
        run.Status = "approved";
        run.StageLog = PayCalculator.Stage(run.StageLog, "approved", now, by, new Dictionary<string, object?>
        {
            ["instanceId"] = outcome.InstanceId,
            ["approvers"] = approvers,
            ["dualApproval"] = dual,
            ["resultsFingerprint"] = reviewed,
            ["documentHash"] = review["documentHash"]?.GetValue<string>(),
        });
        EmploymentApplier.Bump(run, now, by);
        await PayRunStageService.PublishAsync(db, run, PayRunEvents.Approved, now, by, new Dictionary<string, object?>
        {
            ["approvers"] = approvers,
            ["dual_approval"] = dual,
            ["instance_id"] = outcome.InstanceId,
        }, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await PayRunStageService.MirrorAsync(db, run, now, by, cancellationToken).ConfigureAwait(false);
    }
}
