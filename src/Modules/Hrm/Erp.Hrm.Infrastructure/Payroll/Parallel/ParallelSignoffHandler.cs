using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Expenses;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Payroll.Parallel;

/// <summary>
/// The end of the approval of a parallel-run comparison (document type <c>hrm.parallel_run_signoff</c>, slice S1.62a Build item 5; FR-HRM-PAY-35, FR-XM-32, FR-XM-05), on the deciding transaction.
/// Approved: the comparison must still be the current, worked-out one; it becomes signed off with the deciding person, the time and the final summary (acceptances included) and never changes
/// again. A person who imported, compared or accepted a difference of it cannot decide (the kernel excludes the subjects; the database repeats it and the refusal rolls the decision back).
/// Rejected, returned, withdrawn or cancelled: the comparison stays as it is and a new request may be made.
/// </summary>
internal sealed class ParallelSignoffHandler(IServiceProvider services, IClock clock) : IWorkflowOutcomeHandler
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public string DocumentType => ParallelNames.SignoffDocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        if (outcome.Outcome != WorkflowOutcomes.Approved)
        {
            return;
        }

        await using var db = await ExpenseOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.parallel_runs where id = {outcome.DocumentId} for update", cancellationToken).ConfigureAwait(false);
        var run = await db.Set<ParallelRun>().FirstOrDefaultAsync(r => r.Id == outcome.DocumentId && r.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.data.not_found");
        if (run.Status != ParallelStatuses.Compared || run.SupersededAt is not null)
        {
            throw new WorkflowException(ParallelRunService.NotSignable);
        }

        var rows = await db.Set<ParallelRunDifference>().AsNoTracking().Where(d => d.ParallelRunId == run.Id && d.CompareNo == run.CompareNo)
            .Select(d => new { d.EmploymentId, d.EmployeeKey, d.Class, d.Accepted, d.IsNet, d.Difference }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var head = ParallelRules.Summarize([.. rows.Select(r => ((Guid?)r.EmploymentId, (string?)r.EmployeeKey, r.Class, r.Accepted, r.IsNet, r.Difference))]);
        if (!ParallelRules.MaySignOff(head))
        {
            throw new WorkflowException(ParallelRunService.UnexplainedNow, [head.Unexplained.ToString(System.Globalization.CultureInfo.InvariantCulture)]); // an acceptance was taken back, or it was compared again, while the request waited (R-3638)
        }

        var now = clock.UtcNow;
        run.Status = ParallelStatuses.SignedOff;
        run.SignedOffBy = outcome.DecidedBy;
        run.SignedOffAt = outcome.DecidedAt;
        run.Summary = JsonSerializer.SerializeToDocument(new
        {
            compareNo = run.CompareNo, toleranceAmount = run.Tolerance, tolerancePercent = run.TolerancePercent, signedOffAt = outcome.DecidedAt,
            head = ParallelRunService.HeadView(head),
        }, Web);
        EmploymentApplier.Bump(run, now, outcome.DecidedBy);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { ConstraintName: "ck_parallel_runs_rules" })
        {
            throw new WorkflowException(ParallelRunService.OwnComparison);
        }
    }
}
