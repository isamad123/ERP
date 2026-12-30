using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Attendance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Attendance.Sites;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Attendance.Location.Journeys;

/// <summary>
/// Who has a field journey (slice S1.81a; CR-199 Part A, R-1915 to R-1918, FR-XM-32). The server counts the people an assignment names on its first day; more than the company's number
/// <c>hrm.att.journey_approval_above</c>, or any number while it is not set, waits for a second person (kind <c>hrm.field_journey.assign</c>). Counted are all people the same person has assigned and
/// whose assignment still runs or is planned, not those of one assignment alone (X1, R-3334). Ending never waits.
/// </summary>
internal sealed class FieldJourneyAssignmentService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IOrgStructure org,
    IHeldChanges held,
    ICustomFieldCatalog customFields,
    EmploymentApplier applier,
    Erp.Kernel.Contracts.Metadata.IOptionListReader optionLists,
    AttendanceSettingReader settings) : IFieldJourneyAssignmentService
{
    /// <summary>The most assignments one list answers, newest first.</summary>
    private const int Listed = 200;

    private readonly FieldJourneyWriter _writer = new(db, org, settings);
    private readonly FieldJourneyPeople _people = new(db, scope, fields, accessLog, org);
    private readonly FieldJourneyRuleWords _words = new(db, org, customFields, optionLists);

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(Guid? companyId, bool includeEnded, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (await RefusedAsync(companyId, ct).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var company = companyId!.Value;
        var today = await applier.TodayAsync(company, clock.UtcNow, ct).ConfigureAwait(false);
        var query = db.Set<FieldJourney>().AsNoTracking().Where(j => j.CompanyId == company);
        if (!includeEnded)
        {
            query = query.Where(j => j.WithdrawnAt == null && (j.ValidTo == null || j.ValidTo > today));
        }

        var rows = await query.OrderByDescending(j => j.CreatedAt).ThenByDescending(j => j.Id).Take(Listed).ToListAsync(ct).ConfigureAwait(false);
        var series = rows.Select(r => r.SeriesId).Distinct().ToList();
        var newest = await db.Set<FieldJourney>().AsNoTracking().Where(j => series.Contains(j.SeriesId) && j.WithdrawnAt == null)
            .GroupBy(j => j.SeriesId).Select(g => new { g.Key, Version = g.Max(j => j.VersionNo) }).ToDictionaryAsync(g => g.Key, g => g.Version, ct).ConfigureAwait(false);
        var ids = rows.Where(r => r.TargetKind == FieldJourneyTargets.Employees).Select(r => r.Id).ToList(); // who a rule or a unit named when it was made is not a list of names (R-3335)
        var members = (await db.Set<FieldJourneyMember>().AsNoTracking().Where(m => ids.Contains(m.JourneyId)).Select(m => new { m.JourneyId, m.EmploymentId }).ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(m => m.JourneyId, m => m.EmploymentId);
        var (people, _) = await _people.ListAsync(await _people.ReadableAsync([.. members.SelectMany(m => m).Distinct()], permissions, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        var units = (await org.FindAsync(OrgRecordKind.OrgUnit, [.. rows.Where(r => r.OrgUnitId is not null).Select(r => r.OrgUnitId!.Value).Distinct()], ct).ConfigureAwait(false)).ToDictionary(u => u.Id);
        var items = new List<object>();
        foreach (var r in rows)
        {
            var current = r.WithdrawnAt is null && newest.GetValueOrDefault(r.SeriesId) == r.VersionNo && (r.ValidTo is null || r.ValidTo > today);
            var waiting = current ? await held.PendingAsync(LocationNames.JourneyAssignKind, r.SeriesId, ct).ConfigureAwait(false) : [];
            var words = r.TargetKind == FieldJourneyTargets.Rule && FieldJourneyCoverage.RuleOf(r.TargetKind, r.Rule, null, false) is { } rule ? await _words.LinesAsync(rule, ct).ConfigureAwait(false) : [];
            items.Add(Body(r, today, current, members[r.Id], units.GetValueOrDefault(r.OrgUnitId ?? Guid.Empty), waiting.Count > 0, words,
                current ? await _writer.WaitingAsync(r, today, ct).ConfigureAwait(false) : 0));
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            companyId = company,
            today,
            approvalAbove = await ThresholdAsync(company, ct).ConfigureAwait(false) is var above && above > 0 ? above : (int?)null,
            truncated = rows.Count == Listed,
            items,
            people,
        });
    }

    public async Task<PeopleResult> PreviewAsync(FieldJourneyWrite write, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        var (plan, refusal) = await PlanAsync(write, null, ct).ConfigureAwait(false);
        if (plan is null)
        {
            return refusal!;
        }

        var (named, _) = await _writer.CountAsync(plan, actor.UserId, ct).ConfigureAwait(false);
        var inAll = await _writer.InAllAsync(plan, named, actor.UserId, await applier.TodayAsync(plan.CompanyId, clock.UtcNow, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        var (people, readable) = await _people.ListAsync(await _people.ReadableAsync([.. named.Select(p => p.Id)], permissions, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            validFrom = plan.ValidFrom,
            total = named.Count,
            notShown = named.Count - Math.Min(readable, FieldJourneyPeople.Shown),
            includesYou = named.Any(p => p.User == actor.UserId),
            inAll, // with the other assignments of the same person (R-3334)
            needsSecondPerson = FieldJourneyRules.NeedsSecondPerson(inAll, await ThresholdAsync(plan.CompanyId, ct).ConfigureAwait(false)),
            people,
        });
    }

    public async Task<PeopleResult> CreateAsync(FieldJourneyWrite write, CancellationToken cancellationToken)
    {
        var (plan, refusal) = await PlanAsync(write, null, cancellationToken).ConfigureAwait(false);
        return plan is null ? refusal! : await WriteAsync(plan, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ChangeAsync(Guid id, FieldJourneyWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var ct = cancellationToken;
        var (row, refused) = await FindAsync(id, write.RowVersion, ct).ConfigureAwait(false);
        if (row is null)
        {
            return refused!;
        }

        var (plan, refusal) = await PlanAsync(write with { CompanyId = row.CompanyId }, row, ct).ConfigureAwait(false); // an assignment never moves to another company
        return plan is null ? refusal! : await WriteAsync(plan, ct).ConfigureAwait(false);
    }

    public async Task<PeopleResult> EndAsync(Guid id, FieldJourneyEnd ending, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ending);
        var ct = cancellationToken;
        var (found, refused) = await FindAsync(id, ending.RowVersion, ct).ConfigureAwait(false);
        if (found is null)
        {
            return refused!;
        }

        return await SiteSupport.InTransactionAsync(db, async () =>
        {
            var now = clock.UtcNow;
            var today = await applier.TodayAsync(found.CompanyId, now, ct).ConfigureAwait(false);
            if (ending.ValidTo is not { } day || day <= today)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["validTo"] = [FieldJourneyRules.TooEarly] });
            }

            var (series, refusal) = await _writer.LockAsync(id, ending.RowVersion, today, ct).ConfigureAwait(false);
            if (refusal is not null)
            {
                return refusal;
            }

            var row = series.First(j => j.Id == id);
            if (await _writer.NamesUserAsync(series, actor.UserId, today, ct).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(FieldJourneyRules.Own);
            }

            return await _writer.StopAsync(series, day, now, actor.UserId, ct).ConfigureAwait(false)
                ? new PeopleResult(PeopleOutcome.Done, Body: Body(row, today, row.WithdrawnAt is null, [], null, false))
                : PeopleResult.Fields(new Dictionary<string, string[]> { ["validTo"] = [FieldJourneyRules.Ended] }); // it ends earlier already
        }, Refusal, ct).ConfigureAwait(false);
    }

    /// <summary>Writes the plan now, or holds it when it covers more people than one person alone may assign (R-1918).</summary>
    private async Task<PeopleResult> WriteAsync(FieldJourneyPlan plan, CancellationToken ct) => await SiteSupport.InTransactionAsync(db, async () =>
    {
        var now = clock.UtcNow;
        var today = await applier.TodayAsync(plan.CompanyId, now, ct).ConfigureAwait(false);
        await _writer.OneAtATimeAsync(plan.CompanyId, ct).ConfigureAwait(false);
        List<FieldJourney> series = [];
        if (plan.BasedOn is { } id)
        {
            (series, var refusal) = await _writer.LockAsync(id, plan.BasedOnRowVersion, today, ct).ConfigureAwait(false);
            if (refusal is not null)
            {
                return refusal;
            }

            if (await _writer.NamesUserAsync(series, actor.UserId, today, ct).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(FieldJourneyRules.Own);
            }
        }

        var (named, own) = await _writer.CountAsync(plan, actor.UserId, ct).ConfigureAwait(false);
        if (own is not null)
        {
            return own;
        }

        var inAll = await _writer.InAllAsync(plan, named, actor.UserId, today, ct).ConfigureAwait(false);
        if (FieldJourneyRules.NeedsSecondPerson(inAll, await ThresholdAsync(plan.CompanyId, ct).ConfigureAwait(false)))
        {
            var payload = JsonSerializer.Serialize(plan, JsonSerializerOptions.Web);
            var request = await held.SubmitAsync(new HeldChangeRequest(LocationNames.JourneyAssignKind, FieldJourneyAccess.Scope.Resource, plan.SeriesId, payload, plan.Note),
                db.Database.CurrentTransaction!.GetDbTransaction(), ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Pending, Body: new { status = "pending", requestId = request, seriesId = plan.SeriesId, peopleCount = named.Count, inAll });
        }

        await _writer.StopAsync(series, plan.ValidFrom, now, actor.UserId, ct).ConfigureAwait(false);
        var row = await _writer.AddAsync(plan, series, named, actor.UserId, null, now, ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: Body(row, today, true, plan.EmploymentIds, null, false));
    }, Refusal, ct).ConfigureAwait(false);

    /// <summary>The request checked into a plan: the permission and company scope, exactly one target, the dates, and that everything named is the company's.</summary>
    private async Task<(FieldJourneyPlan? Plan, PeopleResult? Refusal)> PlanAsync(FieldJourneyWrite write, FieldJourney? basedOn, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (await RefusedAsync(write.CompanyId, ct).ConfigureAwait(false) is { } refused)
        {
            return (null, refused);
        }

        var company = write.CompanyId!.Value;
        var now = clock.UtcNow;
        var errors = new Dictionary<string, string[]>(FieldJourneyRules.Dates(write.ValidFrom, write.ValidTo, await applier.TodayAsync(company, now, ct).ConfigureAwait(false)), StringComparer.Ordinal);
        var note = string.IsNullOrWhiteSpace(write.Note) ? null : write.Note.Trim();
        if (note is { Length: > FieldJourneyRules.MaxNote })
        {
            errors["note"] = [FieldJourneyRules.NoteTooLong];
        }

        var employees = (write.EmploymentIds ?? []).Distinct().ToList();
        JsonElement? rule = write.Rule is { ValueKind: JsonValueKind.Object } json ? json : null;
        var given = (employees.Count > 0 ? 1 : 0) + (rule is not null ? 1 : 0) + (write.OrgUnitId is not null ? 1 : 0);
        var fits = write.TargetKind switch
        {
            FieldJourneyTargets.Employees => employees.Count > 0,
            FieldJourneyTargets.Rule => rule is not null,
            FieldJourneyTargets.Unit => write.OrgUnitId is not null,
            _ => false,
        };
        if (given != 1 || !fits)
        {
            errors["targetKind"] = [FieldJourneyRules.TargetInvalid];
        }
        else if (employees.Count > FieldJourneyRules.MaxMembers)
        {
            errors["employmentIds"] = [FieldJourneyRules.TooManyEmployees];
        }
        else if (rule is { } r)
        {
            var (parsed, error) = PolicyRules.Parse(r, PolicyRules.Attributes);
            if (error is not null)
            {
                errors["rule"] = [error];
            }
            else if (parsed!.Conditions.Count == 0)
            {
                errors["rule"] = [FieldJourneyRules.RuleEmpty]; // for named people and groups only, never everyone (R-1915)
            }
        }

        if (errors.Count > 0)
        {
            return (null, PeopleResult.Fields(errors));
        }

        var plan = new FieldJourneyPlan(basedOn?.SeriesId ?? Guid.CreateVersion7(now), company, basedOn?.Id, basedOn?.RowVersion, write.TargetKind!, employees, rule, write.OrgUnitId,
            write.TargetKind == FieldJourneyTargets.Unit && write.IncludeSubUnits == true, write.ValidFrom!.Value, write.ValidTo, note);
        errors = await _writer.TargetAsync(plan, ct).ConfigureAwait(false);
        if (errors.Count == 0 && employees.Count > 0
            && await (await _people.ReadableAsync(employees, permissions, ct).ConfigureAwait(false)).CountAsync(ct).ConfigureAwait(false) != employees.Count)
        {
            errors["employmentIds"] = [FieldJourneyRules.EmployeeUnknown]; // somebody the maker may not read is answered like somebody who does not exist
        }

        return errors.Count > 0 ? (null, PeopleResult.Fields(errors)) : (plan, null);
    }

    private async Task<(FieldJourney? Row, PeopleResult? Refusal)> FindAsync(Guid id, long? rowVersion, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(LocationPermissions.JourneysManage, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        var row = await db.Set<FieldJourney>().AsNoTracking().FirstOrDefaultAsync(j => j.Id == id, ct).ConfigureAwait(false);
        if (row is null || !await scope.AllowsAsync(row, FieldJourneyAccess.Scope, "manage", Source, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound);
        }

        return rowVersion is null ? (null, PeopleResult.Invalid(SiteErrors.RowVersionRequired))
            : rowVersion != row.RowVersion ? (null, PeopleResult.Conflict(SiteErrors.Concurrency)) : (row, null);
    }

    private async Task<PeopleResult?> RefusedAsync(Guid? companyId, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(LocationPermissions.JourneysManage, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (companyId is not { } company)
        {
            return PeopleResult.Invalid(LocationMapService.CompanyRequired);
        }

        var probe = new FieldJourney { CompanyId = company, TargetKind = FieldJourneyTargets.Employees };
        return await scope.AllowsAsync(probe, FieldJourneyAccess.Scope, "manage", Source, ct).ConfigureAwait(false) ? null : PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
    }

    private Task<int> ThresholdAsync(Guid company, CancellationToken ct) => settings.IntAsync(HrmSettingKeys.HrmAttJourneyApprovalAbove, company, 0, ct);

    /// <summary>The database refusals of the two tables, as keys.</summary>
    internal static PeopleResult? Refusal(Npgsql.PostgresException pg) => pg.ConstraintName switch
    {
        "ex_field_journeys_series_id" or "uq_field_journeys_series_id_version_no" or "ck_field_journeys_rules" => PeopleResult.Conflict(SiteErrors.Concurrency),
        "fk_field_journey_members_employment_id" => PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentIds"] = [FieldJourneyRules.EmployeeUnknown] }),
        _ => null,
    };

    private static object Body(FieldJourney r, DateOnly today, bool current, IEnumerable<Guid> employees, OrgRecord? unit, bool changeWaiting, IReadOnlyList<FieldJourneyRuleLine>? words = null, int waitingPeople = 0) => new
    {
        id = r.Id,
        seriesId = r.SeriesId,
        versionNo = r.VersionNo,
        targetKind = r.TargetKind,
        employmentIds = employees,
        rule = r.Rule?.RootElement,
        ruleWords = (words ?? []).Select(w => new { label = w.Label, names = w.Names }),
        orgUnitId = r.OrgUnitId,
        unitName = unit?.Name,
        includeSubUnits = r.IncludeSubUnits,
        peopleCount = r.PeopleCount,
        note = r.Note,
        validFrom = r.ValidFrom,
        validTo = r.ValidTo,
        state = r.WithdrawnAt is not null ? "withdrawn" : r.ValidFrom > today ? "planned" : r.ValidTo is { } to && to <= today ? "ended" : "active",
        current,
        changeWaiting,
        waitingPeople, // named by the rule or the unit since, and not covered before a second person approves (R-3335)
        createdBy = r.CreatedBy,
        createdAt = r.CreatedAt,
        approvedBy = r.ApprovedBy,
        approvedAt = r.ApprovedAt,
        rowVersion = r.RowVersion,
    };
}
