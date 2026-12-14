using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Packs;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Policies;

/// <summary>
/// Employee-level preview of a staged pack release (slice S1.73a, FR-HRM-POL-05, R-953). The kernel's pack manager says, object by object,
/// what the release would add, update or keep (<c>IPackManager.ImpactAsync</c>); for each <c>policy</c> object that an update would change
/// the pack's parameters are put in place of the version in force for that policy and the same decision as the resolver is taken for the
/// company's current employees (employment data scope applies). A customer-changed policy stays as the customer has it (the pack's value
/// is only offered); a new policy affects nobody until HR assigns it (the pack assigns nobody). Writes nothing.
/// </summary>
internal sealed partial class PolicyService
{
    public async Task<PeopleResult> PackImpactAsync(PolicyPackImpactRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(PolicyPermissions.Manage, cancellationToken).ConfigureAwait(false)
            || !await permissions.HasPermissionAsync(PackPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (string.IsNullOrWhiteSpace(request.PackId))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["packId"] = [PersonService.Required] });
        }

        var impact = await packs.ImpactAsync(request.PackId.Trim(), request.Version, "policy", cancellationToken).ConfigureAwait(false);
        if (impact.Status != 200 || impact.Body is not PackImpactView view)
        {
            return impact.Status == 404 ? PeopleResult.NotFound : PeopleResult.Invalid(impact.ErrorKey ?? "errors.data.invalid_request");
        }

        var results = new List<object>();
        var unreadable = 0;
        foreach (var item in view.Items.Where(i => i.Type == "policy"))
        {
            var shown = await OnePolicyAsync(item, request.AsOf, cancellationToken).ConfigureAwait(false);
            if (shown is null)
            {
                unreadable++;
                continue;
            }

            results.Add(shown);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            packId = view.PackId, fromVersion = view.FromVersion, toVersion = view.ToVersion, view.NeedsSecondApprover, view.Unvalidated,
            policies = results, notShown = unreadable,
        });
    }

    private async Task<object?> OnePolicyAsync(PackImpactItem item, DateOnly? asOf, CancellationToken ct)
    {
        var at = item.Key.IndexOf(':', StringComparison.Ordinal);
        if (item.CompanyId is not { } companyId || at <= 0 || types.Find(item.Key[..at]) is not { } type)
        {
            return null;
        }

        var probe = new Policy { CompanyId = companyId, Code = string.Empty, NameI18n = JsonDocument.Parse("{}"), PolicyType = type.Code, Source = "pack" };
        if (!await scope.AllowsAsync(probe, PolicyAccess.Scope, "manage", Source, ct).ConfigureAwait(false))
        {
            return null;
        }

        var head = new { key = item.Key, companyId, item.Effect };
        var code = item.Key[(at + 1)..];
        var policy = await db.Set<Policy>().AsNoTracking().FirstOrDefaultAsync(p => p.CompanyId == companyId && p.PolicyType == type.Code && p.Code == code, ct).ConfigureAwait(false);
        var parameters = item.PackValue?["parameters"] as JsonObject;
        if (item.Effect != "update" || policy is null || parameters is null)
        {
            // add: nobody is assigned the new policy until HR does it; keep: the customer's value stays; the rest changes nobody's result.
            return new { head.key, head.companyId, head.Effect, total = 0, changed = 0, items = Array.Empty<object>(), note = item.Effect is "add" ? "not_assigned" : item.Effect is "keep" ? "customer_value_stays" : "no_change" };
        }

        // A pack version of a policy starts the day after the upgrade at the earliest (a version in force is never edited), so the preview is of tomorrow unless a date is named.
        var day = asOf ?? (await applier.TodayAsync(companyId, clock.UtcNow, ct).ConfigureAwait(false)).AddDays(1);
        var live = new PolicyResolver(db, types, org);
        var before = await live.SetAsync(type, companyId, day, ct).ConfigureAwait(false);
        if (!before.Versions.TryGetValue(policy.Id, out var inForce))
        {
            return new { head.key, head.companyId, head.Effect, total = 0, changed = 0, items = Array.Empty<object>(), note = "no_version_in_force" };
        }

        var next = new PolicyVersion
        {
            Id = Guid.NewGuid(), PolicyId = policy.Id, Version = inForce.Version + 1, Parameters = JsonDocument.Parse(parameters.ToJsonString()), IsOverridden = false,
            Status = "active", ValidFrom = day, ValidTo = null, CreatedAt = clock.UtcNow, UpdatedAt = clock.UtcNow,
        };
        var after = new LoadedSet(before.Assignments, new Dictionary<Guid, PolicyVersion>(before.Versions) { [policy.Id] = next }, before.Subtrees);
        var people = await PopulationAsync(companyId, null, day, PolicySimulationLimits.Max, ct).ConfigureAwait(false);
        var items = new List<object>();
        foreach (var (employment, who) in people)
        {
            var differences = Differences(PolicyResolver.Decide(type, who, day, before), PolicyResolver.Decide(type, who, day, after));
            if (differences.Count > 0)
            {
                items.Add(new { employmentId = employment.Id, employeeNo = employment.EmployeeNo, differences });
            }
        }

        return new { head.key, head.companyId, head.Effect, total = people.Count, changed = items.Count, items, note = (string?)null };
    }
}
