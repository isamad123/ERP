using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Payroll;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Attendance.Location.Journeys;

/// <summary>
/// The second person's approval of a field journey assignment (slice S1.81a; CR-199 Part A, R-1917, R-1918, FR-XM-32). The kernel refuses the requester; this handler refuses an approver the
/// assignment covers, checks everything again on the approval's transaction, counts the people again, and starts the assignment the day after approval when its first day has come.
/// </summary>
internal sealed class FieldJourneyChangeHandler(IServiceProvider services, IDataScopeFilter scope, IClock clock, ICurrentActor actor) : IHeldChangeHandler
{
    /// <summary>Asked for when a change is handled, never when the handler is made: the kernel lists every handler before a customer is bound.</summary>
    private IOrgStructure Org => services.GetRequiredService<IOrgStructure>();

    public string Kind => LocationNames.JourneyAssignKind;

    public string ApprovePermission => LocationPermissions.JourneysManage;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } plan)
        {
            return false;
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        return await scope.AllowsAsync(new FieldJourney { CompanyId = plan.CompanyId, TargetKind = plan.TargetKind }, FieldJourneyAccess.Scope, "manage", new DbContextScopeSource(db), cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, apply: false, cancellationToken);

    public Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, apply: true, cancellationToken);

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } plan)
        {
            return new HeldChangeDescription(null, []);
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var (people, _) = await new FieldJourneyWriter(db, Org).CountAsync(plan, change.RequestedBy, cancellationToken).ConfigureAwait(false);
        var details = new List<HeldChangeDetail> { new("hrm.field_journey.detail.people", "text", Text: people.Count.ToString(CultureInfo.InvariantCulture)) };
        if (plan.TargetKind == FieldJourneyTargets.Employees)
        {
            var numbers = await db.Set<Employment>().AsNoTracking().Where(e => plan.EmploymentIds.Contains(e.Id)).OrderBy(e => e.EmployeeNo).Select(e => e.EmployeeNo).ToListAsync(cancellationToken).ConfigureAwait(false);
            details.Add(new("hrm.field_journey.detail.employees", "items", Items: numbers));
        }
        else if (plan.OrgUnitId is { } unit)
        {
            foreach (var record in await Org.FindAsync(OrgRecordKind.OrgUnit, [unit], cancellationToken).ConfigureAwait(false))
            {
                details.Add(new(plan.IncludeSubUnits ? "hrm.field_journey.detail.unit_and_below" : "hrm.field_journey.detail.unit", "names", Names: record.Name));
            }
        }

        details.Add(new("hrm.field_journey.detail.from", "date", Date: plan.ValidFrom));
        if (plan.ValidTo is { } to)
        {
            details.Add(new("hrm.field_journey.detail.last_day", "date", Date: to.AddDays(-1)));
        }

        return new HeldChangeDescription(null, details);
    }

    private async Task<HeldChangeProblem?> RunAsync(HeldChange change, DbTransaction transaction, bool apply, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(transaction);
        if (Read(change) is not { } plan)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        var writer = new FieldJourneyWriter(db, Org);
        var now = clock.UtcNow;
        var today = await new EmploymentApplier(db, services.GetRequiredService<ISettings>(), PolicyResolver.For(db, services)).TodayAsync(plan.CompanyId, now, ct).ConfigureAwait(false);
        plan = plan with { ValidFrom = FieldJourneyRules.StartAfterApproval(plan.ValidFrom, today) };
        if (plan.ValidTo is { } to && to <= plan.ValidFrom)
        {
            return new HeldChangeProblem(FieldJourneyRules.TooLate);
        }

        List<FieldJourney> series = [];
        if (plan.BasedOn is { } id)
        {
            (series, var refusal) = await writer.LockAsync(id, plan.BasedOnRowVersion, today, ct).ConfigureAwait(false);
            if (refusal is not null)
            {
                return Problem(refusal);
            }

            if (await writer.NamesUserAsync(series.First(j => j.Id == id), actor.UserId, today, ct).ConfigureAwait(false))
            {
                return new HeldChangeProblem(FieldJourneyRules.OwnApproval, Forbidden: true);
            }
        }

        if ((await writer.TargetAsync(plan, ct).ConfigureAwait(false)).Values.FirstOrDefault() is { } invalid)
        {
            return new HeldChangeProblem(invalid[0]);
        }

        var (people, own) = await writer.CountAsync(plan, change.RequestedBy, ct).ConfigureAwait(false);
        if (own is not null)
        {
            return Problem(own);
        }

        if (people.Any(p => p.User == actor.UserId))
        {
            return new HeldChangeProblem(FieldJourneyRules.OwnApproval, Forbidden: true);
        }

        if (!apply)
        {
            return null;
        }

        try
        {
            await writer.StopAsync(series, plan.ValidFrom, now, actor.UserId, ct).ConfigureAwait(false);
            await writer.AddAsync(plan, series, people.Count, change.RequestedBy, actor.UserId, now, ct).ConfigureAwait(false);
            return null;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg && FieldJourneyAssignmentService.Refusal(pg) is { } refused)
        {
            return Problem(refused);
        }
    }

    private static HeldChangeProblem Problem(PeopleResult result) =>
        new(result.FieldErrors is { Count: > 0 } errors ? errors.Values.First()[0] : result.Error ?? "errors.data.invalid_request", result.Outcome == PeopleOutcome.Forbidden);

    private static FieldJourneyPlan? Read(HeldChange change)
    {
        try
        {
            return JsonSerializer.Deserialize<FieldJourneyPlan>(change.Payload, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
