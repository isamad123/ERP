#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Access;

namespace Erp.IntegrationTests.Location;

/// <summary>
/// S1.81c (R-1927 to R-1929; FR-HRM-ATT-72, FR-HRM-ROL-03, FR-KRN-IAM-13, FR-ADM-ROL-03): the shipped auditor role reached exact punch positions through its pattern
/// <c>hrm.*.read</c>. Through the real API, access engine and PostgreSQL: the auditor is refused at every door, a role that still holds the grant (a customer's edited or copied
/// auditor) sees no position because its own field rules mask the grid cell and hide the exact position, and an upgrade takes the grants from a role the customer never changed and names the others.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class AuditorEvidenceTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Root = LocationRig.Root;
    private static readonly string[] Reserved = ["hrm.location_evidence.read", "hrm.location_map.read", "hrm.candidates.read", "hrm.succession_candidates.read"];
    private static readonly SemaphoreSlim Licensed = new(1, 1);
    private static readonly HashSet<string> LicensedCodes = [];
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForTenantAsync(fx, "geo", services: LocationLogs.AddTo);
        await Licensed.WaitAsync(Ct);
        try
        {
            if (LicensedCodes.Add(_h.Code))
            {
                await LocationRig.LicenseAsync(fx, _h.Code);
            }
        }
        finally
        {
            Licensed.Release();
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Num(decimal d) => d.ToString(CultureInfo.InvariantCulture);

    private async Task<(LocationRig Rig, string Map, Guid EventId, (decimal Lat, decimal Lon) At)> PunchedAsync()
    {
        var r = await LocationRig.CreateAsync(_h);
        var at = LocationRig.North(20m);
        var punch = await r.PunchAsync("in", at);
        Assert.True(punch.Status == HttpStatusCode.Created, punch.Body);
        var day = r.FirstDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return (r, $"{Root}/location-map?companyId={r.Org.Company}&date={day}", LocationRig.EventOf(punch), at);
    }

    private Task<long> PositionViewsAsync(Guid user) =>
        _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.location_evidence'", Ct, user);

    [Trait("Requirement", "FR-HRM-ATT-72")]
    [Trait("Requirement", "FR-HRM-ROL-03")]
    [Fact]
    public async Task FR_HRM_ATT_72_ROL_03_S181c_the_shipped_auditor_reaches_no_position_map_or_evidence_of_a_punch()
    {
        var (r, map, eventId, at) = await PunchedAsync();
        var auditor = await _h.UserAsync(Ct, null, "auditor");

        // The way in that was found: accept the rules of use, then ask for exact positions.
        var use = await _h.PostAsync(auditor, Root + "/location-use/acknowledge", new { version = 1, language = "en" }, Ct);
        foreach (var url in new[] { map + "&precision=exact", map + "&precision=grid", map, $"{Root}/location-evidence/{eventId}", $"{Root}/location-indicators?companyId={r.Org.Company}" })
        {
            var answer = await _h.GetAsync(auditor, url, Ct);
            Assert.DoesNotContain(Num(at.Lat), answer.Body, StringComparison.Ordinal);
            Assert.True(answer.Status == HttpStatusCode.Forbidden, $"{url}: {answer.Status}");
        }

        Assert.Equal(HttpStatusCode.Forbidden, use.Status);
        Assert.Equal(0L, await PositionViewsAsync(auditor));

        // HR Admin is unchanged: positions after the acceptable use, every view logged.
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(hr, Root + "/location-use/acknowledge", new { version = 1, language = "en" }, Ct)).Status);
        var exact = await _h.GetAsync(hr, map + "&precision=exact", Ct);
        Assert.True(exact.Status == HttpStatusCode.OK, exact.Body);
        Assert.Equal(at.Lat, exact.Json.GetProperty("points").EnumerateArray().Single().GetProperty("latitude").GetDecimal());
        Assert.Equal(1L, await PositionViewsAsync(hr));
    }

    [Trait("Requirement", "FR-HRM-ROL-03")]
    [Trait("Requirement", "FR-KRN-IAM-13")]
    [Fact]
    public async Task FR_HRM_ROL_03_IAM_13_S181c_a_role_that_masks_personal_fields_sees_no_position_even_while_it_holds_the_evidence_permission()
    {
        var (r, map, eventId, at) = await PunchedAsync();
        string[] both = ["hrm.location_map.read", "hrm.location_evidence.read"];

        // A customer's copy of the auditor from before the fix: both permissions, and the field rules of the four masked roles (R-534).
        var masked = await _h.RoleAsync(Ct, both, [("*", "all")], [("*", "class:personal", "masked"), ("*", "class:restricted", "hidden")]);
        var viewer = await _h.UserAsync(Ct);
        await _h.AssignAsync(viewer, masked, null, _h.Today.AddDays(-1), null, Ct);
        _ = await _h.PostAsync(viewer, Root + "/location-use/acknowledge", new { version = 1, language = "en" }, Ct);
        foreach (var url in new[] { map + "&precision=exact", map + "&precision=grid", $"{Root}/location-evidence/{eventId}" })
        {
            var answer = await _h.GetAsync(viewer, url, Ct);
            Assert.DoesNotContain(Num(at.Lat), answer.Body, StringComparison.Ordinal);
            Assert.True(answer.Status == HttpStatusCode.Forbidden, $"{url}: {answer.Status} {answer.Body}");
        }

        // The map itself still opens, by site: the verdict, never a position, a cell or a distance.
        var bySite = await _h.GetAsync(viewer, map, Ct);
        Assert.True(bySite.Status == HttpStatusCode.OK, bySite.Body);
        Assert.Equal("site", bySite.Text("precision"));
        Assert.False(bySite.Json.GetProperty("evidence").GetBoolean());
        var point = bySite.Json.GetProperty("points").EnumerateArray().Single();
        Assert.All(new[] { "latitude", "longitude", "cell", "distanceM", "accuracyM" }, f => Assert.Equal(JsonValueKind.Null, point.GetProperty(f).ValueKind));
        Assert.Equal(0L, await PositionViewsAsync(viewer));

        // A second role that opens positions for another company only, or for the person's own record only, opens nothing here.
        var other = await _h.RoleAsync(Ct, both, [("*", "own")]);
        await _h.AssignAsync(viewer, other, null, _h.Today.AddDays(-1), null, Ct);
        var mixed = await _h.GetAsync(viewer, map + "&precision=exact", Ct);
        Assert.DoesNotContain(Num(at.Lat), mixed.Body, StringComparison.Ordinal);
        var one = await _h.GetAsync(viewer, $"{Root}/location-evidence/{eventId}", Ct);
        Assert.True(one.Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound, $"{one.Status} {one.Body}");
        Assert.DoesNotContain(Num(at.Lat), one.Body, StringComparison.Ordinal);
        Assert.Equal(0L, await PositionViewsAsync(viewer));

        // A customer that decides to give such a role positions says so with field rules beside the permission: the cell (personal) and the exact position (restricted).
        var opened = await _h.RoleAsync(Ct, both, [("*", "all")],
            [("*", "class:personal", "masked"), ("*", "class:restricted", "hidden"), ("hrm.location_evidence", "grid_cell", "read_only"), ("hrm.location_evidence", "class:restricted", "read_only")]);
        var chosen = await _h.UserAsync(Ct);
        await _h.AssignAsync(chosen, opened, null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(chosen, Root + "/location-use/acknowledge", new { version = 1, language = "en" }, Ct)).Status);
        var exact = await _h.GetAsync(chosen, map + "&precision=exact", Ct);
        Assert.True(exact.Status == HttpStatusCode.OK, exact.Body);
        Assert.Equal(at.Lat, exact.Json.GetProperty("points").EnumerateArray().Single().GetProperty("latitude").GetDecimal());
        Assert.Equal(1L, await PositionViewsAsync(chosen));
        Assert.True(exact.Json.GetProperty("exact").GetBoolean());
        Assert.Equal(r.Org.Company, exact.Json.GetProperty("companyId").GetGuid());
    }

    /// <summary>
    /// Review S1.81c M1: the exact position is class restricted. A customer that gives the auditor's personal fields back (R-616) opens the grid cell with them, never the exact
    /// position; the export offers the same columns (review L1).
    /// </summary>
    [Trait("Requirement", "FR-HRM-ROL-03")]
    [Trait("Requirement", "FR-HRM-ATT-70")]
    [Trait("Requirement", "FR-KRN-IAM-13")]
    [Fact]
    public async Task FR_HRM_ROL_03_IAM_13_S181c_a_role_that_shows_personal_but_hides_restricted_fields_sees_the_grid_and_never_an_exact_position()
    {
        var (r, map, eventId, at) = await PunchedAsync();
        string[] held = ["hrm.location_map.read", "hrm.location_evidence.read", "itg.exports.run"];

        async Task<Guid> ViewerAsync(params (string Resource, string Field, string Access)[] fields)
        {
            var user = await _h.UserAsync(Ct);
            await _h.AssignAsync(user, await _h.RoleAsync(Ct, held, [("*", "all")], fields), null, _h.Today.AddDays(-1), null, Ct);
            Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(user, Root + "/location-use/acknowledge", new { version = 1, language = "en" }, Ct)).Status);
            return user;
        }

        async Task<string[]> HiddenColumnsAsync(Guid user)
        {
            var columns = new[] { "employeeNo", "latitude", "longitude", "accuracyM", "cell", "distanceM" }.Select(c => new { field = c, label = c }).ToArray();
            var check = await _h.PostAsync(user, "/api/itg/exports/check", new { source = "hrm.location_points", format = "csv", companyId = r.Org.Company, columns, query = new { companyId = r.Org.Company } }, Ct);
            Assert.True(check.Status == HttpStatusCode.OK, check.Body);
            return [.. check.Json.GetProperty("hidden").EnumerateArray().Select(c => c.GetString()!).Order(StringComparer.Ordinal)];
        }

        var viewer = await ViewerAsync(("*", "class:personal", "read_only"), ("*", "class:restricted", "hidden"));
        var grid = await _h.GetAsync(viewer, map, Ct);
        Assert.True(grid.Status == HttpStatusCode.OK, grid.Body);
        Assert.Equal("grid", grid.Text("precision"));
        Assert.False(grid.Json.GetProperty("exact").GetBoolean());
        var cell = grid.Json.GetProperty("points").EnumerateArray().Single();
        Assert.Equal(JsonValueKind.String, cell.GetProperty("cell").ValueKind);
        Assert.NotEqual(at.Lat, cell.GetProperty("latitude").GetDecimal()); // the middle of the cell
        Assert.Equal(JsonValueKind.Null, cell.GetProperty("accuracyM").ValueKind);

        var exact = await _h.GetAsync(viewer, map + "&precision=exact", Ct);
        Assert.True(exact.Status == HttpStatusCode.Forbidden, $"{exact.Status} {exact.Body}");
        var one = await _h.GetAsync(viewer, $"{Root}/location-evidence/{eventId}", Ct);
        Assert.True(one.Status == HttpStatusCode.OK, one.Body);
        Assert.Equal(JsonValueKind.Null, one.Json.GetProperty("position").ValueKind);
        Assert.True(one.Json.GetProperty("positionHidden").GetBoolean());
        Assert.All(new[] { grid.Body, exact.Body, one.Body }, body => Assert.DoesNotContain(Num(at.Lat), body, StringComparison.Ordinal));
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and fields @> '{position}'", Ct, viewer));
        Assert.Equal(["accuracyM", "latitude", "longitude"], await HiddenColumnsAsync(viewer));

        // The export of a role that masks personal fields too offers no position column at all; a role that shows both offers all of them.
        Assert.Equal(["accuracyM", "cell", "distanceM", "latitude", "longitude"], await HiddenColumnsAsync(await ViewerAsync(("*", "class:personal", "masked"), ("*", "class:restricted", "hidden"))));
        Assert.Empty(await HiddenColumnsAsync(await ViewerAsync(("*", "class:personal", "read_only"), ("*", "class:restricted", "read_only"))));

        // Restricted alone is not enough either, and a second role that shows restricted fields only on the viewer's own record opens nobody else's position.
        var restrictedOnly = await ViewerAsync(("*", "class:personal", "masked"), ("*", "class:restricted", "read_only"));
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(restrictedOnly, map + "&precision=exact", Ct)).Status);
        await _h.AssignAsync(viewer, await _h.RoleAsync(Ct, held, [("*", "own")]), null, _h.Today.AddDays(-1), null, Ct);
        var mixed = await _h.GetAsync(viewer, map + "&precision=exact", Ct);
        Assert.DoesNotContain(Num(at.Lat), mixed.Body, StringComparison.Ordinal);
        var mixedOne = await _h.GetAsync(viewer, $"{Root}/location-evidence/{eventId}", Ct);
        Assert.True(mixedOne.Status == HttpStatusCode.OK, mixedOne.Body);
        Assert.DoesNotContain(Num(at.Lat), mixedOne.Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-ADM-ROL-03")]
    [Fact]
    public async Task FR_ADM_ROL_03_S181c_an_upgrade_takes_the_reserved_permissions_from_an_untouched_auditor_and_names_the_edited_and_copied_ones()
    {
        var code = await _h.ProvisionAsync("aev", Ct);
        await using var owner = await _h.OwnerAsync(code, Ct);
        var folders = fx.Migrations.AccessFolders(["hrm"]);
        const string Held = """
            select count(*) from iam.role_permissions rp join iam.permissions p on p.id = rp.permission_id where rp.role_id = $1 and p.code = any($2)
            """;
        var auditor = await _h.RoleIdAsync("auditor", Ct, code);
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(owner, Held, Ct, auditor, Reserved)); // a new customer never has them
        Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(owner, Held, Ct, auditor, new[] { "hrm.persons.read" }));

        // The customer as it was before: the pattern had given the permissions; and a copy the customer made of that role.
        async Task GiveAsync(Guid role) => await AccessHarness.ExecAsync(owner,
            "insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = any($2) on conflict do nothing", Ct, role, Reserved);
        await GiveAsync(auditor);
        var copy = await _h.RoleAsync(Ct, [.. Reserved, "hrm.persons.read"], code: code);
        await AccessHarness.ExecAsync(owner, "update iam.roles set baseline_code = 'auditor' where id = $1", Ct, copy);

        // A role made by hand or by a role pack names no baseline role: it is named for the evidence permission all the same (review M1), not for the others.
        var byHand = await _h.RoleAsync(Ct, ["hrm.location_evidence.read", "hrm.location_map.read"], code: code);
        var handCode = await AccessHarness.ScalarAsync<string>(owner, "select code from iam.roles where id = $1 and baseline_code is null", Ct, byHand);

        var upgrade = await AccessSetup.EnsureAsync(owner, null, folders, _h.Clock.UtcNow, Ct);
        Assert.Equal(Reserved.Length, upgrade.GrantsRevoked);
        Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(owner, Held, Ct, auditor, Reserved));
        Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(owner, Held, Ct, auditor, new[] { "hrm.persons.read" }));
        Assert.Equal((long)Reserved.Length, await AccessHarness.ScalarAsync<long>(owner, Held, Ct, copy, Reserved)); // the customer's own role is never changed
        Assert.Equal(2, upgrade.RolesHoldingExcluded.Count); // never the shipped holder hr_admin
        Assert.Contains($"{handCode} holds hrm.location_evidence.read", upgrade.RolesHoldingExcluded);
        var note = Assert.Single(upgrade.RolesHoldingExcluded, n => !n.StartsWith(handCode + " ", StringComparison.Ordinal));
        Assert.All(Reserved, p => Assert.Contains(p, note, StringComparison.Ordinal));

        // The change is in the customer's own audit trail, as the system's.
        Assert.Equal(1L, await AccessHarness.ScalarAsync<long>(owner, "select count(*) from iam.outbox_messages where event_type = 'iam.role_permissions_changed' and aggregate_id = $1", Ct, auditor));

        // Again: nothing more to do. An auditor the customer edited is left as it is and named (FR-ADM-ROL-03).
        Assert.Equal(0, (await AccessSetup.EnsureAsync(owner, null, folders, _h.Clock.UtcNow, Ct)).GrantsRevoked);
        await GiveAsync(auditor);
        await AccessHarness.ExecAsync(owner, "update iam.roles set updated_by = $2 where id = $1", Ct, auditor, await _h.UserAsync(Ct, code, "tenant_admin"));
        var edited = await AccessSetup.EnsureAsync(owner, null, folders, _h.Clock.UtcNow, Ct);
        Assert.Equal(0, edited.GrantsRevoked);
        Assert.Contains("auditor", edited.EditedRolesLeftAlone);
        Assert.Equal((long)Reserved.Length, await AccessHarness.ScalarAsync<long>(owner, Held, Ct, auditor, Reserved));
        Assert.Equal(3, edited.RolesHoldingExcluded.Count);
        Assert.Contains(edited.RolesHoldingExcluded, n => n.StartsWith("auditor ", StringComparison.Ordinal));
    }
}
