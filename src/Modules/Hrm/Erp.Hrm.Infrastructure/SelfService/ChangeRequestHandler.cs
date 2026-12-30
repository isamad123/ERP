using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.SelfService;

/// <summary>
/// The end of the approval of a change request (document type <c>hrm.change_request</c>, slice S1.26a; FR-HRM-EMP-08, FR-XM-32: the kernel never lets the requester or the
/// subject, who are the same person, decide), on the deciding transaction. Approved: the change is applied as of today in the company's time zone and the request is
/// <c>applied</c>; if the person's data has meanwhile changed so that it cannot apply (a deleted contact, an address already starting that day) the decision is refused
/// with the reason and stays open. Returned: the request stays open and carries the reason so the employee can correct it. Rejected: the record is untouched.
/// Withdrawn or cancelled: <c>cancelled</c>.
/// </summary>
internal sealed class ChangeRequestHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : IWorkflowOutcomeHandler
{
    public string DocumentType => SelfServiceNames.ChangeDocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = new HrmDbContext(services.GetRequiredService<DbContextOptions<HrmDbContext>>());
        db.Database.SetDbConnection(transaction.Connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, cancellationToken).ConfigureAwait(false);
        var row = await db.Set<ChangeRequest>().FirstOrDefaultAsync(x => x.Id == outcome.DocumentId && x.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException(SelfServiceErrors.NotPending);
        if (row.Status != "submitted")
        {
            throw new WorkflowException(SelfServiceErrors.NotPending);
        }

        var now = clock.UtcNow;
        var applier = new EmploymentApplier(db, services.GetRequiredService<ISettings>(), PolicyResolver.For(db, services));
        var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == row.EmploymentId, cancellationToken).ConfigureAwait(false);
        string decision;
        switch (outcome.Outcome)
        {
            case WorkflowOutcomes.Approved:
                {
                    var zone = await applier.ZoneAsync(row.CompanyId, cancellationToken).ConfigureAwait(false);
                    var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
                    var refusal = await new ChangeApplier(db).ApplyAsync(employment.PersonId, row.EntityType, row.EntityId, row.Proposed.RootElement, today, now, actor.UserId, cancellationToken).ConfigureAwait(false);
                    if (refusal is not null)
                    {
                        throw new WorkflowException(refusal);
                    }

                    row.Status = "applied";
                    decision = "approved";
                    break;
                }

            case WorkflowOutcomes.Returned:
                {
                    var values = row.CurrentSnapshot.RootElement.TryGetProperty("values", out var v) ? v.Clone() : (JsonElement?)null;
                    row.CurrentSnapshot = MeService.Snapshot(values, new { reason = outcome.Comment, at = now });
                    EmploymentApplier.Bump(row, now, actor.UserId);
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    Raise(applier, row, employment, "returned", outcome.Comment, now);
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }

            case WorkflowOutcomes.Rejected:
                row.Status = "rejected";
                decision = "rejected";
                break;
            default:
                row.Status = "cancelled";
                decision = "cancelled";
                break;
        }

        // G14: the proof the decision was taken on stays named on the request (the change log and the privacy tools read it there).
        if (services.GetService<IRecordFiles>() is { } files)
        {
            row.FileIds = [.. await files.CurrentAsync(SelfServiceNames.ChangeFiles, row.Id, transaction, cancellationToken).ConfigureAwait(false)];
        }

        EmploymentApplier.Bump(row, now, actor.UserId);
        if (decision != "cancelled")
        {
            Raise(applier, row, employment, decision, outcome.Comment, now);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private void Raise(EmploymentApplier applier, ChangeRequest row, Employment employment, string decision, string? comment, DateTimeOffset now) =>
        applier.RaiseFor(SelfServiceNames.ChangeDecided, "hrm.change_request", row.Id, now, actor.UserId, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["request_id"] = row.Id,
            ["company_id"] = row.CompanyId,
            ["employee_no"] = employment.EmployeeNo,
            ["kind"] = row.EntityType,
            ["decision"] = decision,
            ["comment"] = comment ?? string.Empty,
            ["requested_by_user_id"] = row.CreatedBy,
            ["link"] = "/me/requests",
        });
}
