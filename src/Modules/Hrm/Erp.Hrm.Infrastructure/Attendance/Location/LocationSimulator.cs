using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Geo;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Attendance.Location;

/// <summary>
/// The simulator of an <c>attendance_location</c> policy change (slice S1.64b, R-801, R-886; FR-HRM-ATT-42, POL-07). Read only: every stored phone punch of the company in
/// the last days (its evidence, at most <see cref="MaxPunches"/>) is judged again under the draft with the person's sites and the boundary versions in force on its day,
/// exactly as the capture judged it then (the reported position, accuracy, signals and reason as stored); the answer counts how many results and outcomes would change,
/// by verdict, with no coordinate, no name and no person. A punch whose position was not kept (no retention set) is judged on what was stored without it. Opening the stored
/// positions is a use of the evidence: each run writes one access-log line with the count (slice S1.64c, review S1.64b L6, R-982).
/// </summary>
internal sealed class LocationSimulator(
    HrmDbContext db,
    IClock clock,
    IPermissionChecker permissions,
    ICallerAccess caller,
    IAttendanceSites sites,
    IGeoService geo,
    IFieldEncryptorProvider keys,
    PolicyTypeCatalog catalog,
    EmploymentApplier applier,
    ISensitiveAccessLog accessLog) : ILocationSimulator
{
    public const string CompanyRequired = "errors.hrm.location.company_required";
    /// <summary>What the access log says it showed: counts, never a position.</summary>
    public const string Precision = "simulation";

    public const string DaysInvalid = "errors.hrm.location.simulation_days";
    public const string DraftRequired = "errors.hrm.location.simulation_draft";
    public const int MaxDays = 90;
    public const int MaxPunches = 20_000;

    public async Task<PeopleResult> SimulateAsync(LocationSimulation simulation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(simulation);
        if (simulation.CompanyId is not { } company)
        {
            return PeopleResult.Invalid(CompanyRequired);
        }

        if (!await permissions.HasPermissionAsync(PolicyPermissions.Manage, cancellationToken).ConfigureAwait(false)
            || !await caller.CoversCompanyAsync(PolicyPermissions.Manage, company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (simulation.Days is not { } days || days is < 1 or > MaxDays)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["days"] = [DaysInvalid] });
        }

        JsonElement parameters;
        if (simulation.PolicyVersionId is { } versionId)
        {
            var found = await (from v in db.Set<PolicyVersion>().AsNoTracking()
                               join p in db.Set<Policy>().AsNoTracking() on v.PolicyId equals p.Id
                               where v.Id == versionId && p.CompanyId == company && p.PolicyType == AttendanceLocationPolicy.PolicyType
                               select v.Parameters).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (found is null)
            {
                return PeopleResult.NotFound;
            }

            parameters = found.RootElement.Clone();
        }
        else if (simulation.Parameters is { ValueKind: JsonValueKind.Object } typed)
        {
            parameters = typed;
        }
        else
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["parameters"] = [DraftRequired] });
        }

        var errors = catalog.Check(catalog.Find(AttendanceLocationPolicy.PolicyType)!, parameters);
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors.ToDictionary(e => "parameters." + e.Key, e => e.Value, StringComparer.Ordinal));
        }

        var draft = AttendanceLocationPolicy.Parse(parameters);
        var today = await applier.TodayAsync(company, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var since = today.AddDays(-(days - 1));
        var rows = await (from v in db.Set<LocationEvidence>().AsNoTracking()
                          join e in db.Set<AttendanceEvent>().AsNoTracking() on new { Id = v.EventId, Date = v.EventDate } equals new { e.Id, Date = e.EventDate }
                          where v.CompanyId == company && v.EventDate >= since && v.EventDate <= today
                          orderby v.EventDate, v.Id
                          select new { v.EmploymentId, v.EventDate, v.CapturedAt, v.Position, v.AccuracyM, v.LocationStatus, v.Result, v.AtFieldDuty, v.NetworkStatus, v.RiskFlags, v.Reason, e.Direction, e.IsException })
            .Take(MaxPunches + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        var truncated = rows.Count > MaxPunches;
        var enc = await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        var siteCache = new Dictionary<(Guid, DateOnly), EmployeeSites?>();
        var changes = new Dictionary<(string From, string To), int>();
        var outcomes = new Dictionary<string, int>(StringComparer.Ordinal);
        var currentOutcomes = new Dictionary<string, int>(StringComparer.Ordinal);
        var changedOutcome = 0;
        var judgedWithoutPosition = 0;
        var opened = 0;
        foreach (var r in rows.Take(MaxPunches))
        {
            if (!siteCache.TryGetValue((r.EmploymentId, r.EventDate), out var mine))
            {
                mine = await sites.SitesOfAsync(r.EmploymentId, r.EventDate, r.CapturedAt, cancellationToken).ConfigureAwait(false);
                siteCache[(r.EmploymentId, r.EventDate)] = mine;
            }

            GeoPoint? position = r.Position is { } sealedPosition ? LocationEvidenceCodec.Open(sealedPosition, enc) : null;
            if (position is not null)
            {
                opened++;
            }

            var status = r.LocationStatus;
            if (status == LocationStatuses.Ok && position is null)
            {
                judgedWithoutPosition++;
            }

            var judgements = new List<FenceJudgement>();
            if (position is not null && mine is not null)
            {
                foreach (var site in mine.Sites.Where(s => s.ExpiresAt is null || r.CapturedAt < s.ExpiresAt))
                {
                    judgements.AddRange(site.Fences.Select(f => new FenceJudgement(site.SiteId, f.FenceId, geo.Judge(f.Shape, position, r.AccuracyM ?? 0m, draft.ToleranceM, draft.AccuracyThresholdM))));
                }
            }

            var flags = r.RiskFlags.RootElement;
            bool Flag(string name) => flags.TryGetProperty(name, out var f) && f.ValueKind == JsonValueKind.True;
            var facts = new CaptureFacts(r.Direction, status, judgements, mine is { Sites.Count: > 0 }, r.AtFieldDuty ? FieldDutyPlace.There : FieldDutyPlace.None, r.AccuracyM, Flag("mock_reported"), Flag("mock_seen_on_device"), Flag("clock_skew"),
                Flag("late_sync"), r.NetworkStatus == "offline", r.Reason);
            var decision = LocationCaptureRules.Decide(draft, facts);

            // A punch without a kept position judged "ok" can only be judged on its stored result; the simulation keeps that result rather than invent one.
            var newResult = status == LocationStatuses.Ok && position is null ? r.Result : decision.Result;
            var newOutcome = Name(decision.Outcome);
            var oldOutcome = r.IsException == true ? (Flag("late_sync") ? "in_review" : "flagged") : "accepted";
            if (newResult != r.Result)
            {
                changes[(r.Result, newResult)] = changes.GetValueOrDefault((r.Result, newResult)) + 1;
            }

            if (newOutcome != oldOutcome)
            {
                changedOutcome++;
            }

            outcomes[newOutcome] = outcomes.GetValueOrDefault(newOutcome) + 1;
            currentOutcomes[oldOutcome] = currentOutcomes.GetValueOrDefault(oldOutcome) + 1;
        }

        // Review S1.64b L6 (R-982): opening stored positions to judge them again is a use of the evidence, even though only counts leave the server: one access-log line
        // per run, with the number of positions opened and what the run covered.
        if (opened > 0)
        {
            await accessLog.RecordAsync("hrm.location_evidence", null, ["position"], "view", opened, "policy_simulation",
                LocationMapRules.ViewScope(company, since, today, null, null, null, Precision), cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            companyId = company,
            from = since,
            to = today,
            punches = Math.Min(rows.Count, MaxPunches),
            truncated,
            judgedWithoutPosition,
            changedResults = changes.Values.Sum(),
            changedOutcomes = changedOutcome,
            resultChanges = changes.OrderByDescending(c => c.Value).ThenBy(c => c.Key.From, StringComparer.Ordinal).ThenBy(c => c.Key.To, StringComparer.Ordinal)
                .Select(c => new { from = c.Key.From, to = c.Key.To, count = c.Value }),
            current = currentOutcomes,
            simulated = outcomes,
        });
    }

    private static string Name(CaptureOutcome outcome) => outcome switch
    {
        CaptureOutcome.Accepted => "accepted",
        CaptureOutcome.Flagged => "flagged",
        CaptureOutcome.InReview => "in_review",
        _ => "rejected",
    };
}
