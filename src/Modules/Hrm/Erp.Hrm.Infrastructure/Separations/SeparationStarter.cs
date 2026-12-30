using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.Separations;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Separations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Access;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;

namespace Erp.Hrm.Infrastructure.Separations;

/// <summary>What a new separation is made from (already checked by the caller).</summary>
internal sealed record NewSeparation(
    Employment Employment, string Kind, DateOnly SubmittedOn, NoticePlan Plan, DateOnly? Asked, int? Shortfall, string? ExitReasonCode, string? Note, bool RecordedByHr, Guid? SourceProbationId, DateOnly Today);

/// <summary>
/// Makes a separation and puts it on its route (slice S1.25b Build items 4 and 5), for the service (an employee's resignation, HR's recorded exit) and for the probation outcome (a
/// termination after "not confirm"). The row is saved, then the request starts on the route of <c>hrm.separation</c> (the employee is its subject, so never an approver: FR-XM-32), or, when HR
/// records an exit and the company's setting says no approval, the separation is accepted at once. The caller holds the transaction and commits it.
/// </summary>
internal sealed class SeparationStarter(HrmDbContext db, EmploymentApplier applier, SeparationLifecycle lifecycle, IWorkflowService workflow, ISettings settings)
{
    /// <summary>The row and whether it waits for approval (false: accepted at once).</summary>
    public async Task<(Separation Row, bool Pending)> StartAsync(NewSeparation spec, DbTransaction transaction, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var employment = spec.Employment;
        var needsApproval = true;
        if (spec.RecordedByHr)
        {
            var value = (await settings.GetAsync(HrmSettingKeys.HrmSepRecordedExitNeedsApproval, new SettingContext(employment.CompanyId, null), ct).ConfigureAwait(false)).Value;
            needsApproval = value.ValueKind != JsonValueKind.False;
        }

        var row = new Separation
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = employment.CompanyId,
            EmploymentId = employment.Id,
            Kind = spec.Kind,
            SubmittedOn = spec.SubmittedOn,
            NoticePeriodDays = spec.Plan.NoticeDays,
            RequestedLastDay = spec.Asked,
            LastWorkingDay = spec.Plan.LastWorkingDay,
            NoticeShortfallDays = spec.Shortfall,
            ExitReasonCode = string.IsNullOrWhiteSpace(spec.ExitReasonCode) ? null : spec.ExitReasonCode.Trim(),
            ReasonNote = string.IsNullOrWhiteSpace(spec.Note) ? null : spec.Note.Trim(),
            SourceProbationId = spec.SourceProbationId,
            Status = SeparationStatuses.Submitted,
            CreatedAt = now,
            CreatedBy = actor,
            UpdatedAt = now,
            UpdatedBy = actor,
            RowVersion = 1,
        };
        db.Add(row);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (!needsApproval)
        {
            await lifecycle.AcceptAsync(row, transaction, spec.Today, now, actor, ct).ConfigureAwait(false);
            return (row, false);
        }

        var manager = await DocumentJobContext.ManagerUserAsync(db, employment.Id, spec.Today, ct).ConfigureAwait(false);
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["company"] = JsonSerializer.SerializeToElement(employment.CompanyId.ToString()),
            ["kind"] = JsonSerializer.SerializeToElement(spec.Kind),
            ["employment"] = JsonSerializer.SerializeToElement(employment.Id.ToString()),
            ["employee_no"] = JsonSerializer.SerializeToElement(employment.EmployeeNo),
            ["last_working_day"] = JsonSerializer.SerializeToElement(spec.Plan.LastWorkingDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ["manager_step"] = JsonSerializer.SerializeToElement(spec.Kind == SeparationStatuses.Resignation && manager is not null),
            ["recorded_by_hr"] = JsonSerializer.SerializeToElement(spec.RecordedByHr),
        };
        if (employment.UserRef is { } subject)
        {
            values["employee"] = JsonSerializer.SerializeToElement(subject.ToString());
        }

        if (manager is { } line)
        {
            values["line_manager"] = JsonSerializer.SerializeToElement(line.ToString());
        }

        var users = await OwnRows.UsersOfAsync(db, employment.PersonId, ct).ConfigureAwait(false);
        var started = await workflow.StartAsync(new WorkflowStartRequest(SeparationEvents.DocumentType, row.Id, row.CompanyId, users, values), transaction, ct).ConfigureAwait(false);
        row.WorkflowInstanceId = started.InstanceId;
        var payload = SeparationLifecycle.Payload(row, employment);
        SeparationLifecycle.KeepFromPerson(payload, row, employment, users);
        applier.RaiseFor(SeparationEvents.Submitted, SeparationEvents.AggregateType, row.Id, now, actor, payload);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return (row, true);
    }
}
