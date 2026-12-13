using Erp.Kernel.Domain.ControlPlane;

namespace Erp.UnitTests.ControlPlane;

/// <summary>Slice S1.63a Build item 2: batches with canaries first and the stop rules of a fleet run (FR-KRN-TEN-11; rulings R-671, R-672).</summary>
public sealed class FleetRulesTests
{
    private static FleetCandidate C(string code, string env = "production", string cluster = "c1", bool flagged = false) =>
        new(Guid.CreateVersion7(), code, env, cluster, flagged);

    private static FleetPlanRequest Request(int batch, string[]? canaries = null, bool flagged = true) =>
        new(canaries ?? [], flagged, batch, 10m, 2);

    [Fact]
    public void FR_KRN_TEN_11_named_and_flagged_canaries_make_the_first_batches_non_production_first()
    {
        var a = C("acme");
        var b = C("beta", flagged: true);
        var bUat = C("beta", env: "uat", flagged: true);
        var d = C("delta", cluster: "c0");
        var e = C("echo");
        var z = C("zulu", env: "sandbox");
        var batches = FleetRules.Plan([e, d, a, b, bUat, z], Request(2, ["acme"]));

        Assert.Equal(4, batches.Count);
        Assert.True(batches[0].Canary);
        Assert.Equal([bUat.DatabaseId, a.DatabaseId], batches[0].Databases); // non-production canary first, then by code
        Assert.True(batches[1].Canary);
        Assert.Equal([b.DatabaseId], batches[1].Databases);
        Assert.False(batches[2].Canary);
        Assert.Equal([z.DatabaseId, d.DatabaseId], batches[2].Databases); // non-production first, then cluster, then code
        Assert.Equal([e.DatabaseId], batches[3].Databases);
        Assert.Equal([1, 2, 3, 4], batches.Select(x => x.No));
    }

    [Fact]
    public void FR_KRN_TEN_11_flagged_databases_are_canaries_only_when_asked_and_every_candidate_is_in_one_batch()
    {
        var all = Enumerable.Range(0, 7).Select(i => C($"t{i}", flagged: i % 3 == 0)).ToList();
        var noFlags = FleetRules.Plan(all, Request(3, flagged: false));
        Assert.DoesNotContain(noFlags, x => x.Canary);
        var withFlags = FleetRules.Plan(all.Append(all[0]), Request(3));
        Assert.Equal(3, withFlags.Where(x => x.Canary).Sum(x => x.Databases.Count));
        Assert.Equal(all.Select(c => c.DatabaseId).Order(), withFlags.SelectMany(x => x.Databases).Order());
    }

    [Theory]
    [InlineData(null, 2, 10, FleetErrors.LimitRequired)]
    [InlineData("-1", 2, 10, FleetErrors.LimitRequired)]
    [InlineData("100.5", 2, 10, FleetErrors.LimitRequired)]
    [InlineData("0.0000001", 2, 10, FleetErrors.LimitRequired)]
    [InlineData("10", null, 10, FleetErrors.ParallelRequired)]
    [InlineData("10", 0, 10, FleetErrors.ParallelRequired)]
    [InlineData("10", 33, 10, FleetErrors.ParallelRequired)]
    [InlineData("10", 2, 0, FleetErrors.BatchSize)]
    [InlineData("0", 1, 1, null)]
    [InlineData("12.5", 32, 500, null)]
    public void FR_KRN_TEN_11_the_failure_limit_and_the_parallelism_have_no_default(string? limit, int? parallel, int batch, string? error) =>
        Assert.Equal(error, FleetRules.Validate(new FleetPlanRequest([], false, batch, limit is null ? null : decimal.Parse(limit, System.Globalization.CultureInfo.InvariantCulture), parallel)));

    [Theory]
    [InlineData(0, 0, "0", false)]
    [InlineData(1, 10, "10", false)] // exactly at the limit does not exceed it
    [InlineData(2, 10, "10", true)]
    [InlineData(1, 3, "33.333333", true)] // 100 > 99.999999: exact decimal, no rounding
    [InlineData(1, 3, "33.34", false)]
    [InlineData(1, 1, "0", true)]
    public void FR_KRN_TEN_11_failure_percent_is_compared_in_exact_decimal(int failed, int finished, string limit, bool exceeds) =>
        Assert.Equal(exceeds, FleetRules.ExceedsLimit(failed, finished, decimal.Parse(limit, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void FR_KRN_TEN_11_a_failed_canary_stops_the_run_unless_the_run_continues_and_a_release_by_two_people_does_not_count()
    {
        FleetTenantState[] tenants =
        [
            new(1, true, FleetTenantStatuses.Maintenance, null),
            new(1, true, FleetTenantStatuses.Succeeded, null),
            new(2, false, FleetTenantStatuses.Pending, null),
        ];
        Assert.Equal(FleetStopReasons.CanaryFailed, FleetRules.StopReason(tenants, continueOnCanaryFailure: false, 100m));
        Assert.Null(FleetRules.StopReason(tenants, continueOnCanaryFailure: true, 50m));
        Assert.Equal(FleetStopReasons.FailureLimit, FleetRules.StopReason(tenants, continueOnCanaryFailure: true, 49m));

        tenants[0] = new(1, true, FleetTenantStatuses.Maintenance, "held");
        Assert.Equal(FleetStopReasons.CanaryFailed, FleetRules.StopReason(tenants, false, 100m)); // held still counts
        tenants[0] = new(1, true, FleetTenantStatuses.Maintenance, "released");
        Assert.Null(FleetRules.StopReason(tenants, false, 0m));
        tenants[0] = new(1, true, FleetTenantStatuses.Succeeded, null); // retried successfully
        Assert.Null(FleetRules.StopReason(tenants, false, 0m));
        Assert.Equal(FleetErrors.CanaryFailed, FleetRules.ResumeRefusal(FleetStopReasons.CanaryFailed));
        Assert.Equal(FleetErrors.FailureLimit, FleetRules.ResumeRefusal(FleetStopReasons.FailureLimit));
    }

    [Fact]
    public void FR_KRN_TEN_11_skipped_and_pending_tenants_are_not_finished()
    {
        FleetTenantState[] tenants =
        [
            new(2, false, FleetTenantStatuses.Failed, null),
            new(2, false, FleetTenantStatuses.Succeeded, null),
            new(3, false, FleetTenantStatuses.Skipped, null),
            new(3, false, FleetTenantStatuses.Pending, null),
        ];
        Assert.Null(FleetRules.StopReason(tenants, false, 50m)); // 1 of 2 finished = 50 %, not above
        Assert.Equal(FleetStopReasons.FailureLimit, FleetRules.StopReason(tenants, false, 49.999999m));
    }

    [Fact]
    public void FR_ADM_PLT_05_a_plan_for_200_tenants_places_each_once_in_batches_of_at_most_the_size_canaries_first()
    {
        // Review L6: counted, never timed (CLAUDE.md: no wall-clock thresholds); the service writes the plan's rows in one statement.
        var candidates = Enumerable.Range(0, 200).Select(i => C($"t{i:D3}", env: i % 10 == 0 ? "uat" : "production", cluster: $"c{i % 4}", flagged: i % 25 == 0)).ToList();
        var batches = FleetRules.Plan(candidates, Request(20, ["t001", "t002"]));
        var placed = batches.SelectMany(b => b.Databases).ToList();
        Assert.Equal(200, placed.Count);
        Assert.Equal(candidates.Select(c => c.DatabaseId).Order(), placed.Order());
        Assert.All(batches, b => Assert.InRange(b.Databases.Count, 1, 20));
        Assert.True(batches[0].Canary);
        Assert.Equal(batches.Count, batches.Select(b => b.No).Distinct().Count());
        Assert.DoesNotContain(batches.SkipWhile(b => b.Canary), b => b.Canary); // canary batches come first, all of them
    }

    [Fact]
    public void FR_ADM_PLT_05_fleet_permissions_follow_the_role_matrix_and_fleet_requests_are_approved_by_another_admin()
    {
        // R-677 as built: read_only keeps exactly tenants and audit (S1.17 fixed matrix), licensing has no fleet duty.
        Assert.Equal([PlatformRoles.PlatformAdmin, PlatformRoles.Provisioning, PlatformRoles.Support], PlatformRoles.All.Where(r => PlatformRoles.Allows(r, PlatformPermissions.FleetRead)));
        Assert.Equal([PlatformRoles.Provisioning], PlatformRoles.All.Where(r => PlatformRoles.Allows(r, PlatformPermissions.FleetRun)));
        Assert.Equal([PlatformRoles.Provisioning], PlatformRoles.All.Where(r => PlatformRoles.Allows(r, PlatformPermissions.FleetRetry)));
        foreach (var kind in new[] { PlatformRequestKinds.FleetRun, PlatformRequestKinds.TenantMaintenance, PlatformRequestKinds.FleetRollback })
        {
            Assert.Equal(PlatformPermissions.FleetRun, PlatformRequestRules.AskPermission(kind));
            Assert.Equal([PlatformRoles.PlatformAdmin], PlatformRoles.All.Where(r => PlatformRequestRules.MayApprove(kind, r)));
        }
    }
}
