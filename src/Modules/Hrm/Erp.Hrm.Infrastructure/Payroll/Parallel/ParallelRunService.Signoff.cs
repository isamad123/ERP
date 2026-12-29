using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Payroll.Parallel;

internal sealed partial class ParallelRunService
{
    /// <summary>
    /// Asks for the sign-off (Build item 5): the current comparison, worked out, with its tolerance, goes to the approval route of document type <c>hrm.parallel_run_signoff</c>. The person who
    /// imported it, worked it out or accepted a difference of it is a subject of the request, so the engine never lets them decide (FR-XM-32; the database repeats it).
    /// </summary>
    public async Task<PeopleResult> RequestSignoffAsync(Guid id, CancellationToken cancellationToken)
    {
        var (run, failure) = await FindAsync(id, ParallelPermissions.Manage, "update", cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        if (run!.Status != ParallelStatuses.Compared || run.SupersededAt is not null)
        {
            return PeopleResult.Conflict(NotSignable, new Dictionary<string, object?> { ["status"] = run.Status });
        }

        var rows = await db.Set<ParallelRunDifference>().AsNoTracking().Where(d => d.ParallelRunId == run.Id && d.CompareNo == run.CompareNo)
            .Select(d => new { d.EmploymentId, d.EmployeeKey, d.Class, d.Accepted, d.IsNet, d.Difference, d.AcceptedBy }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var head = ParallelRules.Summarize([.. rows.Select(r => ((Guid?)r.EmploymentId, (string?)r.EmployeeKey, r.Class, r.Accepted, r.IsNet, r.Difference))]);
        if (!ParallelRules.MaySignOff(head))
        {
            return PeopleResult.Conflict(Unexplained, new Dictionary<string, object?> { ["count"] = head.Unexplained });
        }

        var subjects = new List<Guid> { actor.UserId };
        subjects.AddRange(new[] { run.ImportedBy, run.ComparedBy }.Where(g => g is not null).Select(g => g!.Value));
        subjects.AddRange(rows.Where(r => r.AcceptedBy is not null).Select(r => r.AcceptedBy!.Value));
        subjects = [.. subjects.Distinct()];

        var runNo = await db.Set<PayRun>().AsNoTracking().Where(p => p.Id == run.PayRunId).Select(p => p.RunNo).FirstAsync(cancellationToken).ConfigureAwait(false);
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["company"] = JsonSerializer.SerializeToElement(run.CompanyId),
            ["legacy_label"] = JsonSerializer.SerializeToElement(run.LegacyLabel ?? string.Empty),
            ["run_no"] = JsonSerializer.SerializeToElement(runNo),
            ["period_start"] = JsonSerializer.SerializeToElement(run.PeriodStart?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty),
            ["period_end"] = JsonSerializer.SerializeToElement(run.PeriodEnd?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty),
            ["employees"] = JsonSerializer.SerializeToElement(head.Employees),
            ["matching_percent"] = JsonSerializer.SerializeToElement(head.MatchingFraction is { } f ? decimal.Round(f * 100m, 2) : 0m),
            ["accepted"] = JsonSerializer.SerializeToElement(head.Accepted),
            ["unexplained"] = JsonSerializer.SerializeToElement(head.Unexplained),
            ["compare_no"] = JsonSerializer.SerializeToElement(run.CompareNo),
        };
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var started = await workflow.StartAsync(new WorkflowStartRequest(ParallelNames.SignoffDocumentType, run.Id, run.CompanyId, subjects, values), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Pending, Body: new { id = run.Id, status = run.Status, instanceId = started.InstanceId, openTaskIds = started.OpenTaskIds });
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey, ex.Details.Count == 0 ? null : new Dictionary<string, object?> { ["details"] = ex.Details });
        }
    }
}
