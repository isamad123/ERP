using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Timesheets;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Expenses;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Timesheets;

/// <summary>
/// The end of the approval of a week (document type <c>hrm.timesheet</c>, slice S1.90, FR-HRM-ATT-22, FR-XM-05, FR-XM-32: the kernel never lets the person decide their own week). Approved: the
/// version is locked, and the version it corrects becomes "superseded" in the same transaction, so exactly one version counts. Returned, rejected, withdrawn or cancelled: the week is the
/// person's draft again, with what the approver wrote (R-2724), unless the person has left: then every end but the approval is refused, whoever asks for it (R-2794); only a returned request can be sent again, so any other end clears it and the next sending starts a new one.
/// </summary>
internal sealed class TimesheetHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : IWorkflowOutcomeHandler
{
    public string DocumentType => TimesheetEvents.DocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, System.Data.Common.DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await ExpenseOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var sheet = await db.Set<Timesheet>().FirstOrDefaultAsync(t => t.Id == outcome.DocumentId && t.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.data.not_found");
        var now = clock.UtcNow;
        if (outcome.Outcome == WorkflowOutcomes.Approved)
        {
            if (sheet.Status != "submitted")
            {
                throw new WorkflowException(TimesheetRules.NotApproved);
            }

            if (sheet.PreviousId is { } previousId)
            {
                var previous = await db.Set<Timesheet>().FirstAsync(t => t.Id == previousId, cancellationToken).ConfigureAwait(false);
                previous.Status = "superseded";
                previous.SupersededAt = now;
                EmploymentApplier.Bump(previous, now, actor.UserId);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false); // first: only one approved version of a week may stand at any time
            }

            sheet.Status = "approved";
            sheet.ApprovedAt = outcome.DecidedAt;
            sheet.ApprovedBy = outcome.DecidedBy;
        }
        else if (!outcome.WasReturned && await db.Set<Employment>().AnyAsync(e => e.Id == sheet.EmploymentId && e.Status == "separated", cancellationToken).ConfigureAwait(false))
        {
            throw new WorkflowException(TimesheetRules.PersonLeft); // nobody could finish the draft: the week keeps waiting and can be approved (R-2794)
        }
        else
        {
            sheet.Status = "draft";
            sheet.ReturnNote = outcome.DecidedBy == sheet.CreatedBy || string.IsNullOrWhiteSpace(outcome.Comment) ? null : outcome.Comment.Trim();
            if (outcome.Outcome != WorkflowOutcomes.Returned)
            {
                sheet.WorkflowInstanceId = null;
            }
        }

        EmploymentApplier.Bump(sheet, now, actor.UserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
