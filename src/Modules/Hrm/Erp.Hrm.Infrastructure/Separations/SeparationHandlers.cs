using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Separations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Checklists;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Leave;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Separations;

/// <summary>Builds the lifecycle on a database context bound to a transaction (the approval's end and the held withdrawal run inside the deciding transaction).</summary>
internal static class SeparationLifecycles
{
    public static (SeparationLifecycle Lifecycle, EmploymentApplier Applier) On(HrmDbContext db, IServiceProvider services)
    {
        var applier = new EmploymentApplier(db, services.GetRequiredService<ISettings>(), PolicyResolver.For(db, services));
        var launcher = new ChecklistLauncher(db, applier, services.GetRequiredService<IRoleDirectory>(), services.GetRequiredService<IOrgStructure>());
        return (new SeparationLifecycle(db, applier, launcher, services.GetRequiredService<IWorkflowQueries>()), applier);
    }
}

/// <summary>
/// The end of the approval of a separation (document type <c>hrm.separation</c>, slice S1.25b; FR-HRM-ONB-03, FR-XM-32: the kernel never lets the requester or the employee decide), on the
/// deciding transaction. Approved: the separation is accepted, the employment goes on notice and the offboarding checklist starts. Rejected: rejected. Withdrawn or cancelled: withdrawn.
/// Returned: it stays submitted for the requester to resubmit.
/// </summary>
internal sealed class SeparationWorkflowHandler(IServiceProvider services, IClock clock, ICurrentActor actor) : IWorkflowOutcomeHandler
{
    public string DocumentType => SeparationEvents.DocumentType;

    public async Task OnOutcomeAsync(WorkflowOutcome outcome, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var db = await LeaveOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var separation = await db.Set<Separation>().FirstOrDefaultAsync(s => s.Id == outcome.DocumentId && s.CompanyId == outcome.CompanyId, cancellationToken).ConfigureAwait(false)
            ?? throw new WorkflowException(SeparationErrors.WrongStatus);
        if (separation.Status != SeparationStatuses.Submitted)
        {
            throw new WorkflowException(SeparationErrors.WrongStatus);
        }

        var now = clock.UtcNow;
        var (lifecycle, applier) = SeparationLifecycles.On(db, services);
        switch (outcome.Outcome)
        {
            case WorkflowOutcomes.Approved:
                var today = await applier.TodayAsync(separation.CompanyId, now, cancellationToken).ConfigureAwait(false);
                await lifecycle.AcceptAsync(separation, transaction, today, now, actor.UserId, cancellationToken).ConfigureAwait(false);
                break;
            case WorkflowOutcomes.Rejected:
                await lifecycle.CloseAsync(separation, SeparationStatuses.Rejected, now, actor.UserId, cancellationToken).ConfigureAwait(false);
                break;
            case WorkflowOutcomes.Returned:
                break;
            default:
                await lifecycle.CloseAsync(separation, SeparationStatuses.Withdrawn, now, actor.UserId, cancellationToken).ConfigureAwait(false);
                break;
        }
    }
}

/// <summary>
/// Applies the held withdrawal of an accepted separation when a second person approves it (Q10; FR-XM-32: the kernel refuses the maker). The approver needs
/// <c>hrm.separations.reverse_approve</c> and the separation in their data scope; everything is checked again on the approval's transaction, and the last working day must not have passed.
/// </summary>
internal sealed class SeparationReverseHandler(IServiceProvider services, IDataScopeFilter scope, IClock clock, ICurrentActor actor, ISettings settings) : IHeldChangeHandler
{
    public string Kind => SeparationEvents.ReverseHeldKind;

    public string ApprovePermission => SeparationPermissions.ReverseApprove;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        await using var db = await LeaveOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var row = await ReadRowAsync(db, change, cancellationToken).ConfigureAwait(false);
        return row is not null && !await IsOwnAsync(db, row, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsActionAsync(row, SeparationAccess.Scope, ApprovePermission, new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
    }

    private Task<bool> IsOwnAsync(HrmDbContext db, Separation row, CancellationToken cancellationToken)
    {
        var user = actor.UserId;
        return db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == row.EmploymentId && e.UserRef == user, cancellationToken);
    }

    public async Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        await using var db = await LeaveOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var row = await ReadRowAsync(db, change, cancellationToken).ConfigureAwait(false);
        if (row is null || await IsOwnAsync(db, row, cancellationToken).ConfigureAwait(false))
        {
            return new HeldChangeProblem("errors.data.not_found"); // nobody asks for or approves the withdrawal of their own exit (R-1757)
        }

        if (row.Status != SeparationStatuses.Accepted)
        {
            return new HeldChangeProblem(SeparationErrors.NotAccepted);
        }

        var today = await new EmploymentApplier(db, settings, PolicyResolver.For(db, services)).TodayAsync(row.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        return row.LastWorkingDay is { } last && last < today ? new HeldChangeProblem(SeparationErrors.LastDayPassed) : null;
    }

    public async Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (await CheckAsync(change, transaction, cancellationToken).ConfigureAwait(false) is { } problem)
        {
            return problem;
        }

        await using var db = await LeaveOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var row = (await ReadRowAsync(db, change, cancellationToken, track: true).ConfigureAwait(false))!;
        var (lifecycle, _) = SeparationLifecycles.On(db, services);
        await lifecycle.WithdrawAcceptedAsync(row, clock.UtcNow, actor.UserId, cancellationToken).ConfigureAwait(false);
        return null;
    }

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        await using var db = await LeaveOnTransaction.OpenAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var row = await ReadRowAsync(db, change, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return new HeldChangeDescription(null, []);
        }

        var employeeNo = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == row.EmploymentId).Select(e => e.EmployeeNo).FirstAsync(cancellationToken).ConfigureAwait(false);
        return new HeldChangeDescription(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = "Withdraw the separation of " + employeeNo, ["ur"] = employeeNo + " کی علیحدگی واپس لیں" },
            [
                new HeldChangeDetail("hrm.separation.detail.kind", "text", Text: row.Kind),
                new HeldChangeDetail("hrm.separation.detail.last_working_day", "date", Date: row.LastWorkingDay),
                new HeldChangeDetail("hrm.separation.detail.reason", "text", Text: change.Reason),
            ]);
    }

    private static async Task<Separation?> ReadRowAsync(HrmDbContext db, HeldChange change, CancellationToken ct, bool track = false)
    {
        SeparationReverseHeld? held;
        try
        {
            held = JsonSerializer.Deserialize<SeparationReverseHeld>(change.Payload, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }

        if (held is null)
        {
            return null;
        }

        var query = track ? db.Set<Separation>() : db.Set<Separation>().AsNoTracking();
        return await query.FirstOrDefaultAsync(s => s.Id == held.SeparationId, ct).ConfigureAwait(false);
    }
}
