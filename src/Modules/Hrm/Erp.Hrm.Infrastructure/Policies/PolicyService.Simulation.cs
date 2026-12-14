using System.Text.Json;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.People;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Policies;

/// <summary>
/// Simulation of a policy change before activation (slice S1.73a, FR-HRM-POL-07, R-954). The "after" side is the same pure decision the
/// resolver makes (<see cref="PolicyResolver.Decide"/>) over a candidate assignment set and/or a draft version substituted for the version
/// in force; the "before" side is the set in force. Nothing is written. Employees are named ones or the current employees of the company
/// the caller may read (their employment data scope), at most 500; a person is shown by employee number only.
/// </summary>
internal sealed partial class PolicyService
{
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    public async Task<PeopleResult> SimulateAsync(PolicySimulationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(PolicyPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (type, company, problem) = await TypeAndCompanyAsync(request.CompanyId, request.PolicyType, "manage", cancellationToken).ConfigureAwait(false);
        if (problem is not null)
        {
            return problem;
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var today = await applier.TodayAsync(company, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var from = request.EffectiveFrom ?? today;
        var limit = request.Limit is { } l and > 0 ? Math.Min(l, PolicySimulationLimits.Max) : PolicySimulationLimits.Max;
        if (request.Assignments is null && request.DraftVersionId is null)
        {
            errors["assignments"] = [PersonService.Required];
        }

        var writer = Writer;
        var live = new PolicyResolver(db, types, org);
        var before = await live.SetAsync(type!, company, from, cancellationToken).ConfigureAwait(false);

        // After: the candidate set (or the set in force) with the draft version in place of the version in force for its policy.
        LoadedSet after;
        if (request.Assignments is not null)
        {
            var (set, setErrors) = await writer.PrepareAsync(type!, company, request.Assignments, cancellationToken).ConfigureAwait(false);
            foreach (var (k, v) in setErrors ?? [])
            {
                errors[k] = v;
            }

            after = set is null ? before : await live.CompleteAsync(set, from, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            after = before;
        }

        if (request.DraftVersionId is { } draftId)
        {
            var draft = await db.Set<PolicyVersion>().AsNoTracking().FirstOrDefaultAsync(v => v.Id == draftId, cancellationToken).ConfigureAwait(false);
            var owner = draft is null ? null : await db.Set<Policy>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == draft.PolicyId, cancellationToken).ConfigureAwait(false);
            if (draft is null || owner is null || owner.CompanyId != company || owner.PolicyType != type!.Code)
            {
                errors["draftVersionId"] = [PersonService.Required];
            }
            else if (draft.Status != "draft")
            {
                errors["draftVersionId"] = [PolicyErrors.NotDraft];
            }
            else
            {
                var versions = new Dictionary<Guid, PolicyVersion>(after.Versions) { [draft.PolicyId] = draft };
                after = new LoadedSet(after.Assignments, versions, after.Subtrees);
            }
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var people = await PopulationAsync(company, request.EmploymentIds, from, limit, cancellationToken).ConfigureAwait(false);
        var items = new List<object>();
        var changed = 0;
        foreach (var (employment, who) in people)
        {
            var was = PolicyResolver.Decide(type!, who, from, before);
            var will = PolicyResolver.Decide(type!, who, from, after);
            var differences = Differences(was, will);
            var isChanged = differences.Count > 0;
            changed += isChanged ? 1 : 0;
            items.Add(new { employmentId = employment.Id, employeeNo = employment.EmployeeNo, changed = isChanged, before = Shown(was), after = Shown(will), differences });
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            policyType = type!.Code, companyId = company, effectiveFrom = from, total = items.Count, changed, unchanged = items.Count - changed,
            truncated = request.EmploymentIds is null && items.Count >= limit, items,
        });
    }

    /// <summary>Named employments of the company, or its current employees, that the caller may read (employment data scope), by employee number.</summary>
    private async Task<List<(Employment Employment, PolicyAttributes Attributes)>> PopulationAsync(Guid company, IReadOnlyList<Guid>? named, DateOnly day, int limit, CancellationToken ct)
    {
        var all = await PolicyAttributeReader.CompanyAsync(db, company, CurrentStatuses, day, ct).ConfigureAwait(false);
        var pool = named is null ? all : all.Where(p => named.Contains(p.Employment.Id)).ToList();
        var readable = await ReadableAsync([.. pool.Select(p => p.Employment.Id)], ct).ConfigureAwait(false);
        return [.. pool.Where(p => readable.Contains(p.Employment.Id)).Take(limit)];
    }

    private static object Shown(PolicyResolution r) => new
    {
        outcome = r.Outcome,
        reason = r.Reason,
        policies = r.Matches.Select(m => new { m.PolicyId, m.PolicyCode, m.VersionId, m.Version, m.Layer, m.Precedence }),
    };

    /// <summary>What differs between two decisions: the policy that applies, its version, or a parameter (names of the changed keys).</summary>
    private static List<object> Differences(PolicyResolution was, PolicyResolution will)
    {
        var result = new List<object>();
        if (was.Outcome != will.Outcome || was.Reason != will.Reason)
        {
            result.Add(new { kind = "outcome", from = was.Outcome + (was.Reason is null ? string.Empty : ":" + was.Reason), to = will.Outcome + (will.Reason is null ? string.Empty : ":" + will.Reason) });
        }

        var wasByPolicy = was.Matches.ToDictionary(m => m.PolicyId);
        var willByPolicy = will.Matches.ToDictionary(m => m.PolicyId);
        foreach (var id in wasByPolicy.Keys.Except(willByPolicy.Keys))
        {
            result.Add(new { kind = "policy_removed", policyId = id, policyCode = wasByPolicy[id].PolicyCode });
        }

        foreach (var id in willByPolicy.Keys.Except(wasByPolicy.Keys))
        {
            result.Add(new { kind = "policy_added", policyId = id, policyCode = willByPolicy[id].PolicyCode });
        }

        foreach (var id in willByPolicy.Keys.Intersect(wasByPolicy.Keys))
        {
            var (a, b) = (wasByPolicy[id], willByPolicy[id]);
            if (a.VersionId != b.VersionId)
            {
                result.Add(new { kind = "version", policyId = id, policyCode = a.PolicyCode, from = a.Version, to = b.Version, parameters = ChangedKeys(a.Parameters, b.Parameters) });
            }
        }

        return result;
    }

    private static List<string> ChangedKeys(JsonElement a, JsonElement b)
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        var left = a.ValueKind == JsonValueKind.Object ? a.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetRawText()) : [];
        var right = b.ValueKind == JsonValueKind.Object ? b.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetRawText()) : [];
        foreach (var k in left.Keys.Union(right.Keys))
        {
            if (left.GetValueOrDefault(k) != right.GetValueOrDefault(k))
            {
                keys.Add(k);
            }
        }

        return [.. keys];
    }
}
