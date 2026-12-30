using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Trails;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Trails;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Attendance;
using Erp.Hrm.Infrastructure.Attendance.Sites;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Trails;

/// <summary>
/// A checked version of the rules, ready to write or to hold for a second person (its JSON is the held payload: numbers, ids, role codes and the reason; no name). <paramref name="Viewers"/> is
/// never empty of meaning: an empty list shows trails to no supervisor.
/// </summary>
internal sealed record TrailPolicyPlan(Guid CompanyId, int BasedOn, TrailRecording Rules, IReadOnlyList<Guid> Protected, IReadOnlyList<TrailViewer> Viewers, string? Reason);

/// <summary>Checks and writes versions of a company's trail rules on the context it is given: the caller's own, or the approval's transaction (R-1934).</summary>
internal sealed class TrailPolicyWriter(HrmDbContext db)
{
    /// <summary>The version in force, with the company's rules held for this transaction; the refusal when somebody else changed them since.</summary>
    public async Task<(TrailPolicy? InForce, PeopleResult? Refusal)> LockAsync(TrailPolicyPlan plan, CancellationToken ct)
    {
        await HoldAsync(db, plan.CompanyId, ct).ConfigureAwait(false);
        var row = await TrailRows.PolicyAsync(db, plan.CompanyId, ct).ConfigureAwait(false);
        return (row?.VersionNo ?? 0) == plan.BasedOn ? (row, null) : (row, PeopleResult.Conflict(SiteErrors.Concurrency));
    }

    /// <summary>Holds the company's rules for the transaction: nobody writes a version meanwhile.</summary>
    public static Task<int> HoldAsync(HrmDbContext db, Guid companyId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.trail_policies:" + companyId.ToString("D")}, 0))", ct);

    /// <summary>
    /// The people of the plan who may stand on the protected list: current employees of the company, and whoever the version in force protects already (R-2333). Somebody who left since stays
    /// protected: nobody has to take them off before the rules can change, and they are still protected when the leaving is cancelled.
    /// </summary>
    public async Task<List<Guid>> MayProtectAsync(TrailPolicyPlan plan, TrailPolicy? before, CancellationToken ct)
    {
        var guarded = await TrailRows.ProtectedAsync(db, before?.Id, ct).ConfigureAwait(false);
        var current = await db.Set<Employment>().Where(e => plan.Protected.Contains(e.Id) && e.CompanyId == plan.CompanyId && TrailRows.Current.Contains(e.Status)).Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false);
        return [.. plan.Protected.Where(id => guarded.Contains(id) || current.Contains(id))];
    }

    /// <summary>Whether some role sees more than before; a company starts from <see cref="TrailViewerRules.Start"/> (R-1949).</summary>
    public static bool ShowsMore(TrailPolicyPlan plan, TrailPolicy? before) => TrailViewerRules.ShowsMore(before is null ? TrailViewerRules.Start : TrailWhoSees.Of(before), plan.Viewers);

    public async Task<bool> NeedsSecondPersonAsync(TrailPolicyPlan plan, TrailPolicy? before, CancellationToken ct)
    {
        // Somebody who has left since is not "taken off" the list.
        var guarded = await TrailRows.ProtectedAsync(db, before?.Id, ct).ConfigureAwait(false);
        var dropped = guarded.Except(plan.Protected).ToList();
        var unprotects = dropped.Count > 0 && await db.Set<Employment>().AnyAsync(e => dropped.Contains(e.Id) && TrailRows.Current.Contains(e.Status), ct).ConfigureAwait(false);
        return ShowsMore(plan, before) || TrailRules.RulesNeedSecondPerson(before is null ? null : TrailRows.Recording(before), plan.Rules, unprotects);
    }

    public async Task<TrailPolicy> AddAsync(TrailPolicyPlan plan, TrailPolicy? before, Guid maker, Guid? approver, DateTimeOffset now, CancellationToken ct)
    {
        var r = plan.Rules;
        var row = new TrailPolicy
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = plan.CompanyId,
            VersionNo = plan.BasedOn + 1,
            SampleIntervalMinutes = r.SampleIntervalMinutes,
            MinMovementM = r.MinMovementM,
            AccuracyCeilingM = r.AccuracyCeilingM,
            MaxPointsPerDay = r.MaxPointsPerDay,
            MaxMinutesPerDay = r.MaxMinutesPerDay,
            GraceMinutes = r.GraceMinutes,
            RetentionDays = r.RetentionDays,
            DisplayDelayMinutes = r.DisplayDelayMinutes,
            BatteryFloorPercent = r.BatteryFloorPercent,
            PauseAllowed = r.PauseAllowed,
            PausesPerDay = r.PausesPerDay,
            PauseMaxMinutes = r.PauseMaxMinutes,
            ApprovalAbove = r.ApprovalAbove,
            Viewers = TrailWhoSees.Json(plan.Viewers),
            NoticeAfter = before is null || ShowsMore(plan, before) || TrailRules.AsksAgain(TrailRows.Recording(before), r) ? now : before.NoticeAfter,
            Reason = plan.Reason,
            ApprovedBy = approver,
            ApprovedAt = approver is null ? null : now,
            CreatedAt = now,
            CreatedBy = maker,
            UpdatedAt = now,
            UpdatedBy = approver ?? maker,
        };
        db.Add(row);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        db.AddRange(plan.Protected.Select(e => new TrailProtectedMember { Id = Guid.CreateVersion7(now), CompanyId = plan.CompanyId, PolicyId = row.Id, EmploymentId = e, CreatedAt = now, CreatedBy = maker }));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return row;
    }

    public static PeopleResult? Refusal(PostgresException pg) => pg.ConstraintName switch
    {
        "uq_trail_policies_company_id_version_no" => PeopleResult.Conflict(SiteErrors.Concurrency),
        "fk_trail_policies_company_id" => PeopleResult.NotFound,
        _ => null,
    };
}

/// <summary>
/// The company's trail rules (slice S1.81b, CR-199 Part B; R-1911, R-1912, R-1934): versions written by holders of <c>hrm.trails.configure</c> covering the company. A version that keeps positions
/// longer than a year, lets one person alone assign more people, takes somebody off the protected list or shows a supervisory role more (R-1949) waits for a second person (kind <c>hrm.trail.policy_change</c>).
/// </summary>
internal sealed class TrailPolicyService(HrmDbContext db, IClock clock, ICurrentActor actor, IPermissionChecker permissions, ICallerAccess caller, IHeldChanges held, TrailGate gate, AttendanceSettingReader settings,
    IRoleDirectory roles, IDataScopeFilter scope, IOrgStructure org, EmploymentApplier applier) : ITrailPolicyService
{
    private readonly TrailPolicyWriter _writer = new(db);
    private readonly TrailWhoSees _who = new(roles);

    public async Task<PeopleResult> GetAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (await RefusedAsync(companyId, ct).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var company = companyId!.Value;
        var row = await TrailRows.PolicyAsync(db, company, ct).ConfigureAwait(false);
        var ready = await gate.ReadyAsync(company, ct).ConfigureAwait(false);
        var guarded = await TrailRows.ProtectedAsync(db, row?.Id, ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            companyId = company,
            enabled = await settings.BoolAsync(HrmSettingKeys.HrmTrailEnabled, company, ct).ConfigureAwait(false),
            missing = ready.Refusal, // what still keeps the switch from being turned on, or trails from being recorded
            changeWaiting = (await held.PendingAsync(TrailNames.PolicyKind, company, ct).ConfigureAwait(false)).Count > 0,
            rules = row is null ? null : await BodyAsync(row, guarded, ct).ConfigureAwait(false),
            protectedPeople = await TrailPeople.NumbersAsync(db, scope, guarded, permissions, ct).ConfigureAwait(false), // those the caller may read; the others stay on the list and are only counted
        });
    }

    public async Task<PeopleResult> SaveAsync(TrailPolicyWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var ct = cancellationToken;
        if (await RefusedAsync(write.CompanyId, ct).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var errors = new Dictionary<string, string[]>(TrailRules.Check(write), StringComparer.Ordinal);
        var guarded = (write.ProtectedEmploymentIds ?? []).Distinct().ToList();
        if (guarded.Count > TrailRules.MaxMembers)
        {
            errors["protectedEmploymentIds"] = [TrailErrors.TooManyEmployees];
        }

        var reason = string.IsNullOrWhiteSpace(write.Reason) ? null : write.Reason.Trim();
        if (reason is { Length: > TrailRules.MaxReason })
        {
            errors["reason"] = [TrailErrors.ReasonTooLong];
        }

        foreach (var (field, keys) in write.Viewers is null ? new Dictionary<string, string[]>() : TrailViewerRules.Check(write.Viewers))
        {
            errors[field] = keys;
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var company = write.CompanyId!.Value;
        var viewers = write.Viewers is null
            ? await TrailRows.PolicyAsync(db, company, ct).ConfigureAwait(false) is { } inForce ? TrailWhoSees.Of(inForce) : TrailViewerRules.Start
            : TrailViewerRules.Of(write.Viewers);
        if (write.Viewers is not null && await _who.ProblemsAsync([.. write.Viewers.Select(v => v!.Role!.Trim())], ct).ConfigureAwait(false) is { Count: > 0 } roleProblems)
        {
            return PeopleResult.Fields(roleProblems);
        }

        var plan = new TrailPolicyPlan(company, write.BasedOn ?? 0, TrailRules.Recording(write), guarded, viewers, reason);
        return await SiteSupport.InTransactionAsync(db, async () =>
        {
            var now = clock.UtcNow;
            var (before, conflict) = await _writer.LockAsync(plan, ct).ConfigureAwait(false);
            if (conflict is not null)
            {
                return conflict;
            }

            if (plan.Protected.Except(await _writer.MayProtectAsync(plan, before, ct).ConfigureAwait(false)).ToList() is { Count: > 0 } refusedPeople)
            {
                // Whose number is in the way, as far as the caller may read them; the rest is only "one of the employees".
                var numbers = await TrailPeople.NumbersAsync(db, scope, refusedPeople, permissions, ct).ConfigureAwait(false);
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["protectedEmploymentIds"] = [TrailErrors.EmployeeUnknown] })
                    with { Extensions = new Dictionary<string, object?> { ["employees"] = numbers.Select(n => n.EmployeeNo) } };
            }

            if (await _writer.NeedsSecondPersonAsync(plan, before, ct).ConfigureAwait(false))
            {
                var request = await held.SubmitAsync(new HeldChangeRequest(TrailNames.PolicyKind, "hrm.trail_policies", plan.CompanyId, JsonSerializer.Serialize(plan, JsonSerializerOptions.Web), reason),
                    db.Database.CurrentTransaction!.GetDbTransaction(), ct).ConfigureAwait(false);
                return new PeopleResult(PeopleOutcome.Pending, Body: new { status = "pending", requestId = request });
            }

            var row = await _writer.AddAsync(plan, before, actor.UserId, null, now, ct).ConfigureAwait(false);
            await new TrailCoverage(db, org).CloseAsync(company, await applier.ZoneAsync(company, ct).ConfigureAwait(false), now, now, actor.UserId, ct).ConfigureAwait(false); // fewer people may be assigned alone, or more are protected (R-3336)
            return new PeopleResult(PeopleOutcome.Created, Body: await BodyAsync(row, plan.Protected, ct).ConfigureAwait(false));
        }, TrailPolicyWriter.Refusal, ct).ConfigureAwait(false);
    }

    private async Task<PeopleResult?> RefusedAsync(Guid? companyId, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(TrailPermissions.Configure, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return companyId is not { } company ? PeopleResult.Invalid(TrailErrors.CompanyRequired)
            : await caller.CoversCompanyAsync(TrailPermissions.Configure, company, ct).ConfigureAwait(false) ? null : PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
    }

    private async Task<object> BodyAsync(TrailPolicy p, IEnumerable<Guid> guarded, CancellationToken ct) => new
    {
        id = p.Id,
        versionNo = p.VersionNo,
        sampleIntervalMinutes = p.SampleIntervalMinutes,
        minMovementM = p.MinMovementM,
        accuracyCeilingM = p.AccuracyCeilingM,
        maxPointsPerDay = p.MaxPointsPerDay,
        maxMinutesPerDay = p.MaxMinutesPerDay,
        graceMinutes = p.GraceMinutes,
        retentionDays = p.RetentionDays,
        displayDelayMinutes = p.DisplayDelayMinutes,
        batteryFloorPercent = p.BatteryFloorPercent,
        pauseAllowed = p.PauseAllowed,
        pausesPerDay = p.PausesPerDay,
        pauseMaxMinutes = p.PauseMaxMinutes,
        approvalAbove = p.ApprovalAbove,
        viewers = await _who.BodyAsync(TrailWhoSees.Of(p), ct).ConfigureAwait(false),
        noticeAfter = p.NoticeAfter,
        protectedEmploymentIds = guarded.Order(),
        reason = p.Reason,
        createdBy = p.CreatedBy,
        createdAt = p.CreatedAt,
        approvedBy = p.ApprovedBy,
        approvedAt = p.ApprovedAt,
    };
}

/// <summary>The second person's approval of a company's trail rules (R-1911, R-1934, FR-XM-32); the kernel refuses the requester. Everything is checked again on the approval's transaction.</summary>
internal sealed class TrailPolicyChangeHandler(IServiceProvider services, ICallerAccess caller, IClock clock, ICurrentActor actor) : IHeldChangeHandler
{
    public string Kind => TrailNames.PolicyKind;

    public string ApprovePermission => TrailPermissions.Configure;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) =>
        TrailHeld.Read<TrailPolicyPlan>(change) is { } plan && await caller.CoversCompanyAsync(TrailPermissions.Configure, plan.CompanyId, cancellationToken).ConfigureAwait(false);

    public Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, false, cancellationToken);

    public Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, true, cancellationToken);

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        if (TrailHeld.Read<TrailPolicyPlan>(change) is not { } plan)
        {
            return new HeldChangeDescription(null, []);
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var before = await TrailRows.PolicyAsync(db, plan.CompanyId, cancellationToken).ConfigureAwait(false);
        var guarded = await TrailRows.ProtectedAsync(db, before?.Id, cancellationToken).ConfigureAwait(false);
        var dropped = guarded.Except(plan.Protected).ToList();
        var details = new List<HeldChangeDetail>
        {
            Number("hrm.trail.detail.retention_days", plan.Rules.RetentionDays),
            Number("hrm.trail.detail.interval", plan.Rules.SampleIntervalMinutes),
            new("hrm.trail.detail.approval_above", "text", Text: plan.Rules.ApprovalAbove?.ToString(CultureInfo.InvariantCulture) ?? "-"),
        };
        if (dropped.Count > 0)
        {
            var numbers = await db.Set<Employment>().AsNoTracking().Where(e => dropped.Contains(e.Id)).OrderBy(e => e.EmployeeNo).Select(e => e.EmployeeNo).ToListAsync(cancellationToken).ConfigureAwait(false);
            details.Add(new("hrm.trail.detail.no_longer_protected", "items", Items: numbers));
        }

        // R-1949: who sees what after the change, line by line, and what is new about it.
        var earlier = before is null ? TrailViewerRules.Start : TrailWhoSees.Of(before);
        var sentences = await new TrailWhoSees(services.GetRequiredService<IRoleDirectory>()).SentencesAsync(plan.Viewers, cancellationToken).ConfigureAwait(false);
        details.AddRange(sentences.Select(s => new HeldChangeDetail(TrailViewerRules.ShowsMore(earlier, [s.Viewer]) ? "hrm.trail.detail.sees_more" : "hrm.trail.detail.sees", "names", Names: s.Sentence)));
        return new HeldChangeDescription(null, details);
    }

    private static HeldChangeDetail Number(string label, int value) => new(label, "text", Text: value.ToString(CultureInfo.InvariantCulture));

    private async Task<HeldChangeProblem?> RunAsync(HeldChange change, DbTransaction transaction, bool apply, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (TrailHeld.Read<TrailPolicyPlan>(change) is not { } plan)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        var writer = new TrailPolicyWriter(db);
        var (before, conflict) = await writer.LockAsync(plan, ct).ConfigureAwait(false);
        if (conflict is not null)
        {
            return TrailHeld.Problem(conflict);
        }

        if (TrailPolicyWriter.ShowsMore(plan, before)
            && (await new TrailWhoSees(services.GetRequiredService<IRoleDirectory>()).ProblemsAsync([.. plan.Viewers.Select(v => v.Role)], ct).ConfigureAwait(false)).Values.FirstOrDefault() is { } roleProblem)
        {
            return new HeldChangeProblem(roleProblem[0]);
        }

        // Somebody newly protected may have left since the request: they are left out, never a reason to lose the change.
        var kept = await writer.MayProtectAsync(plan, before, ct).ConfigureAwait(false);
        if (!apply)
        {
            return null;
        }

        var now = clock.UtcNow;
        await writer.AddAsync(plan with { Protected = kept }, before, change.RequestedBy, actor.UserId, now, ct).ConfigureAwait(false);
        var zone = await new EmploymentApplier(db, services.GetRequiredService<ISettings>(), PolicyResolver.For(db, services)).ZoneAsync(plan.CompanyId, ct).ConfigureAwait(false);
        await new TrailCoverage(db, services.GetRequiredService<IOrgStructure>()).CloseAsync(plan.CompanyId, zone, now, now, actor.UserId, ct).ConfigureAwait(false); // R-3336
        return null;
    }
}

/// <summary>Reading a held plan, and a service's refusal as the kernel's.</summary>
internal static class TrailHeld
{
    public static T? Read<T>(HeldChange change)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(change);
        try
        {
            return JsonSerializer.Deserialize<T>(change.Payload, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static HeldChangeProblem Problem(PeopleResult result) =>
        new(result.FieldErrors is { Count: > 0 } errors ? errors.Values.First()[0] : result.Error ?? "errors.data.invalid_request", result.Outcome == PeopleOutcome.Forbidden);
}
