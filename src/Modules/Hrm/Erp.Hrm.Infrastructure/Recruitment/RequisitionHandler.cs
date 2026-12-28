using System.Data.Common;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Expenses;
using Erp.Kernel.Contracts.Numbering;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// The end of the approval of a requisition (document type <c>hrm.requisition</c>, slice S1.66 Build item 1; FR-HRM-REC-01, FR-XM-06, FR-XM-32), on the deciding
/// transaction. Approved: the requisition gets its gap-free number (the numbering service, in this transaction, so a refused decision uses no number) and status
/// approved. Rejected: rejected, for good. Returned: back to draft, keeping the request, so the requester corrects it and sends it again. Withdrawn or cancelled:
/// back to draft without a request. The requester, hiring manager and recruiter never decide (the kernel excludes them as requester and subjects).
/// </summary>
internal sealed class RequisitionHandler(IServiceProvider services, IClock clock, INumberAllocator numbers) : IWorkflowOutcomeHandler
{
    public const string NotPending = "errors.hrm.requisition.not_pending";

    public string DocumentType => RecruitmentNames.RequisitionDocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await ExpenseOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.requisitions where id = {outcome.DocumentId} for update", cancellationToken).ConfigureAwait(false);
        var row = await db.Set<Requisition>().FirstOrDefaultAsync(r => r.Id == outcome.DocumentId && r.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.data.not_found");
        if (!ReturnedRequests.GoesOn(outcome, row.Status == RecruitmentCodes.Pending, row.Status == RecruitmentCodes.Draft && row.WorkflowInstanceId == outcome.InstanceId, NotPending))
        {
            return;
        }

        var now = clock.UtcNow;
        switch (outcome.Outcome)
        {
            case WorkflowOutcomes.Approved:
                var applier = services.GetRequiredService<EmploymentApplier>();
                var today = await applier.TodayAsync(row.CompanyId, now, cancellationToken).ConfigureAwait(false);
                row.RequisitionNo = await numbers.AssignAsync(new NumberRequest(RecruitmentNames.RequisitionNumberType, row.CompanyId, null, today), transaction, cancellationToken).ConfigureAwait(false);
                row.Status = RecruitmentCodes.Approved;
                row.DecidedAt = outcome.DecidedAt;
                row.DecidedBy = outcome.DecidedBy;
                break;
            case WorkflowOutcomes.Rejected:
                row.Status = RecruitmentCodes.Rejected;
                row.DecidedAt = outcome.DecidedAt;
                row.DecidedBy = outcome.DecidedBy;
                row.EndReason = outcome.Comment;
                break;
            case WorkflowOutcomes.Returned:
                row.Status = RecruitmentCodes.Draft;
                break;
            default:
                row.Status = RecruitmentCodes.Draft;
                row.WorkflowInstanceId = null;
                break;
        }

        EmploymentApplier.Bump(row, now, outcome.DecidedBy);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
