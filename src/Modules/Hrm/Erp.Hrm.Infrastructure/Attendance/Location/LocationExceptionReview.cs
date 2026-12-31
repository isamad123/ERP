using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Access;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Attendance;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Attendance.Location;

/// <summary>The values a location exception's review carries (document type <c>hrm.location_exception</c>, <c>workflow.json</c>).</summary>
internal static class LocationExceptionReview
{
    /// <summary>
    /// The reviewer of a route (R-875): <c>supervisor</c> is the line manager of the subject's employment on the day, <c>manager</c> the manager above that one, <c>hr</c> nobody
    /// named (the step falls back to HR administrators, as it does when no manager is found). The employee is never the reviewer (the workflow excludes the subject).
    /// </summary>
    public static async Task<Guid?> ReviewerAsync(IApproverDirectory directory, Guid employmentId, string route, DateOnly day, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(directory);
        var levels = route switch { LocationRoutes.Supervisor => 1, LocationRoutes.Manager => 2, _ => 0 };
        if (levels == 0)
        {
            return null;
        }

        var managers = await directory.ManagersOfSubjectAsync(employmentId.ToString("D"), levels, day, ct).ConfigureAwait(false);
        return managers.Count == 0 ? null : managers.Order().First();
    }

    public static Dictionary<string, JsonElement> Values(AttendanceException row, Employment employment, string route, Guid? reviewer)
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["company"] = JsonSerializer.SerializeToElement(row.CompanyId.ToString()),
            ["employment"] = JsonSerializer.SerializeToElement(employment.Id.ToString()), // the reviewer follows the subject's employment (R-305)
            ["employee_no"] = JsonSerializer.SerializeToElement(employment.EmployeeNo),
            ["work_date"] = JsonSerializer.SerializeToElement(row.WorkDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ["kind"] = JsonSerializer.SerializeToElement(row.Kind),
            ["severity"] = JsonSerializer.SerializeToElement(row.Severity ?? string.Empty),
            ["route"] = JsonSerializer.SerializeToElement(route),
            ["distance_m"] = JsonSerializer.SerializeToElement(row.DistanceM ?? 0m),
            ["reason"] = JsonSerializer.SerializeToElement(row.Reason ?? string.Empty),
        };
        if (employment.UserRef is { } user)
        {
            values["employee"] = JsonSerializer.SerializeToElement(user.ToString());
        }

        if (reviewer is { } person)
        {
            values["reviewer"] = JsonSerializer.SerializeToElement(person.ToString());
        }

        return values;
    }
}

/// <summary>
/// Writes the exception of a stored punch and starts its review by the policy's route, in the transaction of the punch: for a punch of the phone app (S1.64b) and for a check-in in the browser that
/// the rules keep as an exception (X1, R-3330).
/// </summary>
internal static class LocationExceptionRaiser
{
    public static async Task<AttendanceException> RaiseAsync(HrmDbContext db, IWorkflowService workflow, IApproverDirectory approvers, EmploymentApplier applier, Employment e, Guid eventId, DateOnly eventDate,
        CaptureDecision d, string? reason, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var row = new AttendanceException
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = e.CompanyId,
            EmploymentId = e.Id,
            WorkDate = eventDate,
            Kind = d.ExceptionKind!,
            Status = "open",
            EventId = eventId,
            EventDate = eventDate,
            Severity = d.Severity,
            Route = d.Route,
            DistanceM = d.DistanceM,
            Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
            CreatedAt = now,
            CreatedBy = actor,
            UpdatedAt = now,
            UpdatedBy = actor,
        };
        db.Add(row);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (d.Route is { } route)
        {
            var values = LocationExceptionReview.Values(row, e, route, await LocationExceptionReview.ReviewerAsync(approvers, e.Id, route, eventDate, ct).ConfigureAwait(false));
            var started = await workflow.StartAsync(new WorkflowStartRequest(LocationNames.ExceptionDocumentType, row.Id, e.CompanyId, await OwnEmployment.UsersAsync(db, e, ct).ConfigureAwait(false), values),
                db.Database.CurrentTransaction!.GetDbTransaction(), ct).ConfigureAwait(false);
            row.WorkflowInstanceId = started.InstanceId;
            row.RowVersion++;
        }

        applier.RaiseFor(LocationNames.ExceptionRaised, LocationNames.AggregateType, row.Id, now, actor, new Dictionary<string, object?>
        {
            ["exception_id"] = row.Id,
            ["employment_id"] = e.Id,
            ["company_id"] = e.CompanyId,
            ["user_id"] = e.UserRef,
            ["work_date"] = eventDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["kind"] = row.Kind,
            ["review"] = row.Route is not null,
            ["link"] = "/time/punch",
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return row;
    }
}

/// <summary>
/// The end of a location exception's review (document type <c>hrm.location_exception</c>, slice S1.64b Build item 10; FR-HRM-ATT-57 to -60, BR-ATT-C, FR-XM-26, -32;
/// R-875, R-876), on the deciding transaction. Approved: the exception is accepted (a held late punch now counts). Rejected: the exception is rejected and its punch no
/// longer counts. Either way only the day's result changes: the day is processed again, the event and its evidence never change (ATT-60). A decision that would change
/// a locked day is refused (the S1.31 adjustment is the way). Returned: the exception stays open for the employee to answer. Cancelled: refused when the employee
/// withdraws it (review H1, R-875 as amended); cancelled by somebody else it stays open for HR's decide action.
/// The proof files are kept as they stood when decided. The employee is told the decision.
/// </summary>
internal sealed class LocationExceptionHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : IWorkflowOutcomeHandler
{
    public const string DayLocked = LocationExceptionDecision.DayLocked;
    public const string NotOpen = LocationExceptionDecision.NotOpen;
    public const string NotWithdrawable = "errors.hrm.location.review_not_withdrawable";

    public string DocumentType => LocationNames.ExceptionDocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await AttendanceEngine.OnAsync(services, transaction.Connection!, transaction, cancellationToken).ConfigureAwait(false);
        var row = await db.Set<AttendanceException>().FirstOrDefaultAsync(x => x.Id == outcome.DocumentId && x.CompanyId == outcome.CompanyId && x.EventId != null, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException("errors.hrm.attendance.request.not_found");
        // R-3601: "their own" is judged by the person, whichever employment and sign-in it was.
        var person = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == row.EmploymentId).Select(e => e.PersonId).FirstAsync(cancellationToken).ConfigureAwait(false);
        var users = await OwnRows.UsersOfAsync(db, person, cancellationToken).ConfigureAwait(false);
        var own = users.Contains(outcome.DecidedBy) || (outcome.ActingFor is { } actingFor && users.Contains(actingFor));
        if (outcome.Outcome == WorkflowOutcomes.Cancelled)
        {
            // Review S1.64b H1 (R-875 as amended): the review of a flagged punch is not the employee's to withdraw; withdrawn, it could never be decided and the punch would
            // keep counting. Somebody else (an administrator) may cancel it: the exception stays open and HR decides it with the decide action (M1).
            if (row.Status == "open" && own) // whichever sign-in of theirs (R-3952)
            {
                throw new WorkflowException(NotWithdrawable);
            }

            return;
        }

        if (outcome.Outcome == WorkflowOutcomes.Returned)
        {
            return; // open: the employee answers a returned review
        }

        if (own)
        {
            throw new WorkflowException(LocationExceptionService.OwnPunch); // FR-XM-32
        }

        if (await LocationExceptionDecision.ApplyAsync(services, db, row, outcome.Outcome == WorkflowOutcomes.Approved, transaction, clock.UtcNow, actor.UserId, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            throw new WorkflowException(refusal);
        }
    }
}

/// <summary>
/// The decision of a location exception, shared by the end of its review and HR's decision of one without a running review (review S1.64b M1, R-875 as amended). Accepted: a held
/// late punch now counts. Rejected: the punch no longer counts. Either way only the day's result changes: the day is processed again, the event and its evidence never
/// change (ATT-60). A decision that would change a locked day is refused (the S1.31 adjustment is the way, FR-XM-26). The proof files are kept as they stood; the
/// employee is told. Answers the refusal key, or null once applied (the caller saves nothing more and commits).
/// </summary>
internal static class LocationExceptionDecision
{
    public const string DayLocked = "errors.hrm.location.exception_day_locked";
    public const string NotOpen = "errors.hrm.location.exception_not_open";

    public static async Task<string?> ApplyAsync(IServiceProvider services, HrmDbContext db, AttendanceException row, bool approved, DbTransaction transaction, DateTimeOffset now,
        Guid actorId, CancellationToken cancellationToken)
    {
        if (row.Status != "open")
        {
            return NotOpen;
        }

        var holding = LocationExceptionKinds.Holding.Contains(row.Kind);
        var changesDay = approved ? holding : !holding; // approving a held punch makes it count; rejecting a counted one takes it out
        if (changesDay && await services.GetRequiredService<IAttendancePeriodLock>().IsLockedAsync(row.EmploymentId, row.WorkDate, cancellationToken).ConfigureAwait(false))
        {
            return DayLocked;
        }

        row.FileIds = [.. await services.GetRequiredService<IRecordFiles>().CurrentAsync(LocationNames.ExceptionOwnerType, row.Id, transaction, cancellationToken).ConfigureAwait(false)];
        row.Status = approved ? "accepted" : "rejected";
        row.DecidedAt = now;
        row.RowVersion++;
        row.UpdatedAt = now;
        row.UpdatedBy = actorId;
        if (changesDay)
        {
            AttendanceReprocessing.Add(db, row.EmploymentId, row.WorkDate.AddDays(-1), row.WorkDate, "location_review", now, actorId);
        }

        var applier = new EmploymentApplier(db, services.GetRequiredService<ISettings>(), PolicyResolver.For(db, services));
        var user = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == row.EmploymentId).Select(e => e.UserRef).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        applier.RaiseFor(LocationNames.ExceptionDecided, LocationNames.AggregateType, row.Id, now, actorId, new Dictionary<string, object?>
        {
            ["exception_id"] = row.Id,
            ["employment_id"] = row.EmploymentId,
            ["company_id"] = row.CompanyId,
            ["user_id"] = user,
            ["work_date"] = row.WorkDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["kind"] = row.Kind,
            ["decision"] = row.Status,
            ["link"] = "/time/punch",
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return null;
    }
}

/// <summary>
/// Proof files of a location exception (owner type <c>hrm.attendance_exceptions</c>, the exception row; FR-HRM-ATT-56): the employee whose punch it is may add or remove
/// files while the exception is open; the employee, the people with an open approval task of its review, whoever may decide this exception and readers of attendance exceptions whose data scope covers
/// it and whose role shows personal fields of an exception (S1.84a, R-2280) may read; sensitive files are for the same people. Only location exceptions carry files.
/// </summary>
internal sealed class LocationExceptionAttachmentOwner(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IWorkflowQueries approvals, IFieldAccess fields) : IAttachmentOwner, ISensitiveFilesOwner
{
    public string OwnerType => LocationNames.ExceptionOwnerType;

    /// <summary>A proof may show an illness or a family matter, and nobody marks one when uploading: every one is sensitive (S1.84b, R-2295).</summary>
    public bool FilesAreSensitive => true;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var x = await db.Set<AttendanceException>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == ownerId && r.EventId != null, cancellationToken).ConfigureAwait(false);
        if (x is null)
        {
            return null;
        }

        var reader = await permissions.HasPermissionAsync(LocationPermissions.ExceptionsRead, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(x, AttendanceExceptionAccess.Scope, "read", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false)
            && (await scope.AllowsAsync(x, AttendanceExceptionAccess.Scope, "decide", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false) // as the decision asks it: this record, not any record (review S1.84 M1)
                || await Documents.RecordFileRules.ShownAsync(fields, Documents.RecordFileRules.AttendanceExceptions, AttendanceExceptionAccess.Scope, "read", x, cancellationToken).ConfigureAwait(false));
        var employee = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == x.EmploymentId).Select(e => e.UserRef).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var own = employee == actor.UserId;
        var approver = !own && (await approvals.OpenApprovalsOfAsync(actor.UserId, null, cancellationToken).ConfigureAwait(false)).TasksToDecide
            .Any(t => t.DocumentId == x.Id && t.DocumentType == LocationNames.ExceptionDocumentType);
        return new AttachmentOwnerAccess(x.CompanyId, own || reader || approver, own && x.Status == "open", own || approver || reader);
    }
}

/// <summary>Field-duty assignments until S1.67 builds them (slice S1.64b Build item 8): there are none, so mode D flags a punch outside the person's sites for review.</summary>
internal sealed class NoFieldDutyAssignments : IFieldDutyAssignments
{
    public Task<bool> CoversAsync(Guid employmentId, DateTimeOffset at, Erp.Kernel.Contracts.Geo.GeoPoint? position, CancellationToken cancellationToken) => Task.FromResult(false);
}
