using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Metadata;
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

    private Task<DateOnly> TodayAsync(HrmDbContext db, Guid company, CancellationToken ct) =>
        new EmploymentApplier(db, services.GetRequiredService<ISettings>(), PolicyResolver.For(db, services)).TodayAsync(company, clock.UtcNow, ct);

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

    /// <summary>Somebody the assignment covers, today or by the request, does not reject it either: they decide about it neither way (review S1.81 L3, R-1997).</summary>
    public async Task<HeldChangeProblem?> CheckRejectAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } plan)
        {
            return null; // a request nobody can read any more may always be rejected
        }

        if (plan.Maker == actor.UserId)
        {
            return new HeldChangeProblem(FieldJourneyRules.OwnApproval, Forbidden: true); // asked by the system for an assignment of theirs (R-3335)
        }

        var ct = cancellationToken;
        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        var writer = new FieldJourneyWriter(db, Org, services.GetRequiredService<AttendanceSettingReader>());
        var today = await TodayAsync(db, plan.CompanyId, ct).ConfigureAwait(false);
        var series = await db.Set<FieldJourney>().AsNoTracking().Where(j => j.SeriesId == plan.SeriesId).ToListAsync(ct).ConfigureAwait(false);
        var (people, _) = await writer.CountAsync(plan with { ValidFrom = FieldJourneyRules.StartAfterApproval(plan.ValidFrom, today) }, plan.Maker ?? change.RequestedBy, ct).ConfigureAwait(false);
        return await OwnEmployment.AnyAsync(db, [.. people.Select(p => p.Id)], actor.UserId, ct).ConfigureAwait(false) || await writer.NamesUserAsync(series, actor.UserId, today, ct).ConfigureAwait(false)
            ? new HeldChangeProblem(FieldJourneyRules.OwnApproval, Forbidden: true) : null;
    }

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } plan)
        {
            return new HeldChangeDescription(null, []);
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var writer = new FieldJourneyWriter(db, Org, services.GetRequiredService<AttendanceSettingReader>());
        var maker = plan.Maker ?? change.RequestedBy;
        var (people, _) = await writer.CountAsync(plan, maker, cancellationToken).ConfigureAwait(false);
        var today = await TodayAsync(db, plan.CompanyId, cancellationToken).ConfigureAwait(false);
        var inAll = await writer.InAllAsync(plan, people, maker, today, cancellationToken).ConfigureAwait(false);
        var details = new List<HeldChangeDetail>();
        if (plan.BasedOn is { } before && await db.Set<FieldJourney>().AsNoTracking().FirstOrDefaultAsync(j => j.Id == before, cancellationToken).ConfigureAwait(false) is { } current)
        {
            // R-1995: a change of an assignment never reads like a new one.
            details.Add(new("hrm.field_journey.detail.changes", "date", Date: current.ValidFrom));
            details.Add(new("hrm.field_journey.detail.people_before", "text", Text: current.PeopleCount.ToString(CultureInfo.InvariantCulture)));
            if (plan.Maker is not null) // nobody typed this request: it says why it is there (R-3335)
            {
                details.Add(new("hrm.field_journey.detail.grown", "text", Text: (await writer.WaitingAsync(current, today, cancellationToken).ConfigureAwait(false)).ToString(CultureInfo.InvariantCulture)));
            }
        }

        details.Add(new("hrm.field_journey.detail.people", "text", Text: people.Count.ToString(CultureInfo.InvariantCulture)));
        if (inAll > people.Count)
        {
            details.Add(new("hrm.field_journey.detail.in_all", "text", Text: inAll.ToString(CultureInfo.InvariantCulture)));
        }

        if (plan.TargetKind == FieldJourneyTargets.Employees)
        {
            var numbers = await db.Set<Employment>().AsNoTracking().Where(e => plan.EmploymentIds.Contains(e.Id)).OrderBy(e => e.EmployeeNo).Select(e => e.EmployeeNo).ToListAsync(cancellationToken).ConfigureAwait(false);
            details.Add(new("hrm.field_journey.detail.employees", "items", Items: numbers));
        }
        else if (plan.Rule is { } json && PolicyRules.Parse(json, PolicyRules.Attributes).Rule is { } rule)
        {
            var words = new FieldJourneyRuleWords(db, Org, services.GetRequiredService<ICustomFieldCatalog>(), services.GetRequiredService<Erp.Kernel.Contracts.Metadata.IOptionListReader>());
            details.AddRange((await words.LinesAsync(rule, cancellationToken).ConfigureAwait(false)).Select(l => new HeldChangeDetail(l.Label, "names", Names: l.Names)));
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

        if (plan.Maker == actor.UserId)
        {
            return new HeldChangeProblem(FieldJourneyRules.OwnApproval, Forbidden: true); // asked by the system for an assignment of theirs (R-3335)
        }

        var maker = plan.Maker ?? change.RequestedBy;
        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        var writer = new FieldJourneyWriter(db, Org, services.GetRequiredService<AttendanceSettingReader>());
        var now = clock.UtcNow;
        var today = await TodayAsync(db, plan.CompanyId, ct).ConfigureAwait(false);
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

            if (await writer.NamesUserAsync(series, actor.UserId, today, ct).ConfigureAwait(false))
            {
                return new HeldChangeProblem(FieldJourneyRules.OwnApproval, Forbidden: true);
            }
        }

        if ((await writer.TargetAsync(plan, ct).ConfigureAwait(false)).Values.FirstOrDefault() is { } invalid)
        {
            return new HeldChangeProblem(invalid[0]);
        }

        var (people, own) = await writer.CountAsync(plan, maker, ct).ConfigureAwait(false);
        if (own is not null)
        {
            return Problem(own);
        }

        if (await OwnEmployment.AnyAsync(db, [.. people.Select(p => p.Id)], actor.UserId, ct).ConfigureAwait(false))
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
            await writer.AddAsync(plan, series, people, maker, actor.UserId, now, ct).ConfigureAwait(false);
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
