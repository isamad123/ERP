#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Workflow;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;

namespace Erp.IntegrationTests.Sites;

/// <summary>
/// Attendance sites, geo-fences and applicability through the real API, access engine, workflow and PostgreSQL (slice S1.64a; FR-HRM-ATT-23 to -34, FR-KRN-GEO-01, D-36,
/// FR-XM-05, FR-XM-32): a site extends one location; a fence is sealed, versioned and never changed (a past day keeps its version); boundaries are validated and overlaps
/// warned; applicability by rule, by person and by precedence; a temporary site waits for someone else's approval and expires; imports and the policy type are registered.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class SiteTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Root = "/api/hrm/attendance";
    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>The company's today on the harness clock (the test companies keep Karachi time).</summary>
    private static string Day(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, Karachi).DateTime);

    private sealed record Org(Guid Company, (Guid OrgUnit, Guid Branch) Place, Guid Admin, Guid Reader);

    private async Task<Org> OrgAsync()
    {
        var company = await _h.CompanyAsync(Ct);
        var reader = await _h.UserAsync(Ct);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ["hrm.attendance_sites.read"], [("*", "all")]), null, Today.AddDays(-1), null, Ct);
        return new Org(company, await _h.PlaceAsync(company, Ct), await _h.UserAsync(Ct, null, "hr_admin"), reader);
    }

    private async Task<Guid> LocationAsync(Org o)
    {
        var id = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into org.locations (id, company_id, code, name_i18n, branch_id, address, region_code, time_zone, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, '{"en":"Factory"}', $4, '{}', 'SD', 'Asia/Karachi', now(), $5, now(), $5)
            """, Ct, id, o.Company, "LOC" + Guid.NewGuid().ToString("N")[..8], o.Place.Branch, BaselineSeed.SystemUserId);
        return id;
    }

    private async Task<JsonElement> SiteAsync(Org o, object? extra = null)
    {
        var made = await _h.PostAsync(o.Admin, Root + "/sites", extra ?? new { companyId = o.Company, locationId = await LocationAsync(o), kind = "factory" }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json;
    }

    private static object Circle(decimal lat, decimal lon, decimal radius, string? validFrom = null, int? fenceNo = null) =>
        new { shape = "circle", center = new { latitude = lat, longitude = lon }, radiusM = radius, validFrom, fenceNo };

    private async Task<JsonElement> FenceAsync(Org o, Guid site, object body)
    {
        var made = await _h.PostAsync(o.Admin, $"{Root}/sites/{site}/fences", body, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json;
    }

    private async Task<Guid> HireAsync(Org o)
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var answer = await _h.PostAsync(o.Admin, "/api/hrm/employments", EmploymentTestSupport.HireBody(o.Company, o.Place, person: person), Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        return answer.Json.GetProperty("id").GetGuid();
    }

    [Trait("Requirement", "FR-HRM-ATT-23")]
    [Fact]
    public async Task FR_HRM_ATT_23_30_a_site_extends_one_location_needs_a_fence_to_start_and_moves_only_forward()
    {
        var o = await OrgAsync();
        var location = await LocationAsync(o);
        var site = await SiteAsync(o, new { companyId = o.Company, locationId = location, kind = "factory", note = "North gate" });
        var id = site.GetProperty("id").GetGuid();
        Assert.Equal("draft", site.GetProperty("status").GetString());

        // No second site on the same location (ATT-23: no second location master).
        var again = await _h.PostAsync(o.Admin, Root + "/sites", new { companyId = o.Company, locationId = location, kind = "office" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, again.Status);
        Assert.Contains("errors.hrm.site.location_taken", again.Body, StringComparison.Ordinal);

        // A site starts only with a boundary.
        var early = await _h.PostAsync(o.Admin, $"{Root}/sites/{id}/activate", new { rowVersion = 1 }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, early.Status);
        Assert.Contains("errors.hrm.site.no_fence", early.Body, StringComparison.Ordinal);
        await FenceAsync(o, id, Circle(24.8607m, 67.0011m, 150m));
        var active = await _h.PostAsync(o.Admin, $"{Root}/sites/{id}/activate", new { rowVersion = 1 }, Ct);
        Assert.True(active.Status == HttpStatusCode.OK, active.Body);
        Assert.Equal("active", active.Json.GetProperty("status").GetString());
        Assert.Equal(Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), active.Json.GetProperty("effectiveFrom").GetString());
        Assert.True(active.Json.GetProperty("inForceToday").GetBoolean());

        // An active site cannot be archived; deactivating from today is not after its first day; a later day is.
        var version = active.Json.GetProperty("rowVersion").GetInt64();
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Admin, $"{Root}/sites/{id}/archive", new { reason = "x", rowVersion = version }, Ct)).Status);
        var off = await _h.PostAsync(o.Admin, $"{Root}/sites/{id}/deactivate", new { from = Today.AddDays(7).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), reason = "Moved", rowVersion = version }, Ct);
        Assert.True(off.Status == HttpStatusCode.OK, off.Body);
        Assert.Equal("inactive", off.Json.GetProperty("status").GetString());

        // A scheduled end can be taken back before it takes effect.
        var back = await _h.PostAsync(o.Admin, $"{Root}/sites/{id}/activate", new { rowVersion = off.Json.GetProperty("rowVersion").GetInt64() }, Ct);
        Assert.True(back.Status == HttpStatusCode.OK, back.Body);
        Assert.Equal(JsonValueKind.Null, back.Json.GetProperty("effectiveTo").ValueKind);

        // The database refuses a delete and a move to another location (FR-HRM-ATT-30).
        await using var c = await _h.OwnerAsync(ct: Ct);
        Assert.Equal("ck_attendance_sites_rules", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(c, "delete from hrm.attendance_sites where id = $1", Ct, id))).ConstraintName);
        Assert.Equal("ck_attendance_sites_rules", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(c, "update hrm.attendance_sites set location_id = $2 where id = $1", Ct, id, Guid.NewGuid()))).ConstraintName);

        // A reader of sites sees the site but no boundary (geo_fences.read is its own right); HR sees the boundary.
        var read = await _h.GetAsync(o.Reader, $"{Root}/sites/{id}", Ct);
        Assert.True(read.Status == HttpStatusCode.OK, read.Body);
        Assert.Equal(JsonValueKind.Null, read.Json.GetProperty("fences").ValueKind);
        Assert.DoesNotContain("24.8607", read.Body, StringComparison.Ordinal);
        var hr = await _h.GetAsync(o.Admin, $"{Root}/sites/{id}", Ct);
        Assert.Equal(24.8607m, hr.Json.GetProperty("fences")[0].GetProperty("geometry").GetProperty("center").GetProperty("latitude").GetDecimal());
        var list = await _h.GetAsync(o.Reader, $"{Root}/sites?companyId={o.Company}", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        Assert.Equal(1, list.Json.GetProperty("total").GetInt32());
        Assert.Equal(1, list.Json.GetProperty("items")[0].GetProperty("boundaries").GetInt32());
    }

    [Trait("Requirement", "FR-HRM-ATT-30")]
    [Fact]
    public async Task FR_HRM_ATT_30_33_a_fence_is_sealed_versioned_never_changed_and_a_past_day_keeps_its_version()
    {
        var o = await OrgAsync();
        var site = (await SiteAsync(o)).GetProperty("id").GetGuid();
        var first = (await FenceAsync(o, site, Circle(24.8607m, 67.0011m, 100m))).GetProperty("fence");
        var firstId = first.GetProperty("id").GetGuid();

        // Sealed at rest: the coordinates are nowhere in the row or the change log in clear.
        var raw = await _h.ScalarAsync<byte[]>("select geometry from hrm.geo_fences where id = $1", Ct, firstId);
        Assert.DoesNotContain("24.8607", System.Text.Encoding.UTF8.GetString(raw), StringComparison.Ordinal);
        var logged = await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'hrm.geo_fences' and entity_id = $1", Ct, firstId);
        Assert.True(logged >= 1); // FR-HRM-ATT-33: every change is in the change log
        var clear = await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'hrm.geo_fences' and entity_id = $1 and changes::text like '%24.8607%'", Ct, firstId);
        Assert.Equal(0, clear);

        // A change starts tomorrow at the earliest; the version running today ends there.
        var today = await _h.PostAsync(o.Admin, $"{Root}/sites/{site}/fences", Circle(24.8607m, 67.0011m, 200m, Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), 1), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, today.Status);
        Assert.Contains("errors.hrm.fence.change_from_tomorrow", today.Body, StringComparison.Ordinal);
        var second = (await FenceAsync(o, site, Circle(24.8607m, 67.0011m, 200m, Today.AddDays(1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), 1))).GetProperty("fence");
        Assert.Equal(2, second.GetProperty("versionNo").GetInt32());
        Assert.Equal(Today.AddDays(1), await _h.ScalarAsync<DateOnly>("select valid_to from hrm.geo_fences where id = $1", Ct, firstId));

        // The database refuses any change of a boundary and any delete.
        await using var c = await _h.OwnerAsync(ct: Ct);
        Assert.Equal("ck_geo_fences_rules", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(c, "update hrm.geo_fences set radius_m = 500 where id = $1", Ct, firstId))).ConstraintName);
        Assert.Equal("ck_geo_fences_rules", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(c, "delete from hrm.geo_fences where id = $1", Ct, firstId))).ConstraintName);

        // Today is judged by version 1 and tomorrow by version 2, whatever comes later (the resolver of part b reads by day).
        var employment = await HireAsync(o);
        var activated = await _h.PostAsync(o.Admin, $"{Root}/sites/{site}/activate", new { rowVersion = 1 }, Ct);
        Assert.True(activated.Status == HttpStatusCode.OK, activated.Body);
        var row = await _h.PostAsync(o.Admin, $"{Root}/sites/{site}/applicability", new { kind = "primary", employmentId = employment, precedence = 1, validFrom = Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) }, Ct);
        Assert.True(row.Status == HttpStatusCode.Created, row.Body);
        var now = await _h.GetAsync(o.Admin, $"/api/hrm/employments/{employment}/attendance-sites", Ct);
        Assert.True(now.Status == HttpStatusCode.OK, now.Body);
        Assert.Equal(1, now.Json.GetProperty("sites")[0].GetProperty("boundaries")[0].GetProperty("versionNo").GetInt32());
        var later = await _h.GetAsync(o.Admin, $"/api/hrm/employments/{employment}/attendance-sites?asOf={Day(Today.AddDays(1))}", Ct);
        Assert.Equal(2, later.Json.GetProperty("sites")[0].GetProperty("boundaries")[0].GetProperty("versionNo").GetInt32());

        // A version that has not started can be withdrawn; the one before runs on as before. One that started cannot.
        var withdrawn = await _h.PostAsync(o.Admin, $"{Root}/fences/{second.GetProperty("id").GetGuid()}/withdraw", new { rowVersion = 1 }, Ct);
        Assert.True(withdrawn.Status == HttpStatusCode.OK, withdrawn.Body);
        Assert.True(await _h.ScalarAsync<bool>("select valid_to is null from hrm.geo_fences where id = $1", Ct, firstId));
        var started = await _h.PostAsync(o.Admin, $"{Root}/fences/{firstId}/withdraw", new { rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.geo_fences where id = $1", Ct, firstId) }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, started.Status);
        Assert.Contains("errors.hrm.fence.started", started.Body, StringComparison.Ordinal);
    }

    [Trait("Requirement", "FR-HRM-ATT-32")]
    [Fact]
    public async Task FR_HRM_ATT_25_31_32_boundaries_are_validated_files_are_read_and_overlap_is_a_warning()
    {
        var o = await OrgAsync();
        var a = (await SiteAsync(o)).GetProperty("id").GetGuid();
        var b = (await SiteAsync(o)).GetProperty("id").GetGuid();
        await FenceAsync(o, a, Circle(24.8607m, 67.0011m, 150m));

        // A self-intersecting polygon is refused with its place; a pole and the date line are refused.
        var bowTie = await _h.PostAsync(o.Admin, $"{Root}/sites/{b}/fences", new
        {
            shape = "polygon",
            vertices = new[] { new { latitude = 24.860m, longitude = 67.000m }, new { latitude = 24.861m, longitude = 67.001m }, new { latitude = 24.860m, longitude = 67.001m }, new { latitude = 24.861m, longitude = 67.000m } },
        }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, bowTie.Status);
        Assert.Contains("errors.geo.self_intersecting", bowTie.Body, StringComparison.Ordinal);
        var pole = await _h.PostAsync(o.Admin, $"{Root}/sites/{b}/fences", Circle(89.5m, 10m, 100m), Ct);
        Assert.Contains("errors.geo.near_pole", pole.Body, StringComparison.Ordinal);

        // The company's radius limits apply (FR-HRM-ATT-26).
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var set = await _h.PutAsync(admin, "/api/cfg/settings/hrm.att.fence_min_radius_m", new { layer = "company", scopeId = o.Company, value = 50, reason = "test" }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        var small = await _h.PostAsync(o.Admin, $"{Root}/sites/{b}/fences", Circle(24.9m, 67.1m, 20m), Ct);
        Assert.Contains("errors.geo.radius_below_minimum", small.Body, StringComparison.Ordinal);

        // A concave polygon overlapping site A's fence is saved with a warning naming site A.
        var concave = await FenceAsync(o, b, new
        {
            shape = "polygon",
            source = "imported",
            vertices = new[]
            {
                new { latitude = 24.8600m, longitude = 67.0000m }, new { latitude = 24.8600m, longitude = 67.0020m }, new { latitude = 24.8610m, longitude = 67.0020m },
                new { latitude = 24.8610m, longitude = 67.0010m }, new { latitude = 24.8620m, longitude = 67.0010m }, new { latitude = 24.8620m, longitude = 67.0000m },
            },
        });
        var overlap = Assert.Single(concave.GetProperty("overlaps").EnumerateArray());
        Assert.Equal(a, overlap.GetProperty("siteId").GetGuid());

        // The live check answers the same without saving; far away there is no warning.
        var check = await _h.PostAsync(o.Admin, $"{Root}/fences/check", new { companyId = o.Company, siteId = b, shape = "circle", center = new { latitude = 25.5m, longitude = 68.5m }, radiusM = 100m }, Ct);
        Assert.True(check.Status == HttpStatusCode.OK, check.Body);
        Assert.True(check.Json.GetProperty("valid").GetBoolean());
        Assert.Empty(check.Json.GetProperty("overlaps").EnumerateArray());

        // A GeoJSON file is read for the preview; one with a hole is refused.
        var file = await _h.PostAsync(o.Admin, $"{Root}/fences/read-file", new { companyId = o.Company, text = """{"type":"FeatureCollection","features":[{"type":"Feature","properties":{"name":"Yard"},"geometry":{"type":"Polygon","coordinates":[[[67.0,24.86],[67.002,24.86],[67.002,24.862],[67.0,24.86]]]}}]}""" }, Ct);
        Assert.True(file.Status == HttpStatusCode.OK, file.Body);
        Assert.Equal("Yard", Assert.Single(file.Json.GetProperty("shapes").EnumerateArray()).GetProperty("name").GetString());
        var holes = await _h.PostAsync(o.Admin, $"{Root}/fences/read-file", new { companyId = o.Company, text = """{"type":"Polygon","coordinates":[[[67.0,24.86],[67.01,24.86],[67.01,24.87],[67.0,24.86]],[[67.002,24.861],[67.003,24.861],[67.003,24.862],[67.002,24.861]]]}""" }, Ct);
        Assert.False(holes.Json.GetProperty("valid").GetBoolean());
        Assert.Contains("errors.geo.holes_not_supported", holes.Body, StringComparison.Ordinal);

        // No address search provider ships (finding 7).
        var search = await _h.GetAsync(o.Admin, $"{Root}/sites/address-search?q=Karachi", Ct);
        Assert.False(search.Json.GetProperty("configured").GetBoolean());

        // Reading sites is not managing fences (ATT-33: a permission of its own).
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(o.Reader, $"{Root}/sites/{b}/fences", Circle(24.9m, 67.1m, 100m), Ct)).Status);
    }

    [Trait("Requirement", "FR-HRM-ATT-27")]
    [Fact]
    public async Task FR_HRM_ATT_27_28_31_applicability_by_rule_by_person_and_by_precedence_with_the_preview()
    {
        var o = await OrgAsync();
        var factory = (await SiteAsync(o)).GetProperty("id").GetGuid();
        var office = (await SiteAsync(o, new { companyId = o.Company, locationId = await LocationAsync(o), kind = "office" })).GetProperty("id").GetGuid();
        foreach (var s in new[] { factory, office })
        {
            await FenceAsync(o, s, Circle(24.8607m, 67.0011m, 100m));
            var on = await _h.PostAsync(o.Admin, $"{Root}/sites/{s}/activate", new { rowVersion = 1 }, Ct);
            Assert.True(on.Status == HttpStatusCode.OK, on.Body);
        }

        var first = await HireAsync(o);
        var second = await HireAsync(o);
        var unitRule = new { conditions = new[] { new { attribute = "unit", @operator = "equals", values = new[] { o.Place.OrgUnit } } } };

        // The preview of a rule before it is saved names the people it reaches (FR-HRM-ATT-31).
        var preview = await _h.PostAsync(o.Admin, $"{Root}/site-applicability/preview", new { companyId = o.Company, rule = unitRule }, Ct);
        Assert.True(preview.Status == HttpStatusCode.OK, preview.Body);
        Assert.Equal(2, preview.Json.GetProperty("total").GetInt32());
        Assert.Contains(preview.Json.GetProperty("people").EnumerateArray(), p => p.GetProperty("employmentId").GetGuid() == first);

        var today = Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(o.Admin, $"{Root}/sites/{factory}/applicability", new { kind = "primary", rule = unitRule, precedence = 20, validFrom = today }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(o.Admin, $"{Root}/sites/{office}/applicability", new { kind = "primary", employmentId = second, precedence = 10, validFrom = today }, Ct)).Status);

        // Both rule and person, or neither, is refused; a row cannot start in the past.
        var both = await _h.PostAsync(o.Admin, $"{Root}/sites/{office}/applicability", new { kind = "primary", rule = unitRule, employmentId = second, precedence = 1, validFrom = today }, Ct);
        Assert.Contains("errors.hrm.site_applicability.target", both.Body, StringComparison.Ordinal);
        var past = await _h.PostAsync(o.Admin, $"{Root}/sites/{office}/applicability", new { kind = "secondary", rule = unitRule, precedence = 1, validFrom = Today.AddDays(-3).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) }, Ct);
        Assert.Contains("errors.hrm.site.from_in_past", past.Body, StringComparison.Ordinal);

        // The first person's primary is the factory; the second's is the office (lower precedence), with the factory secondary.
        async Task<JsonElement> SitesAsync(Guid e) => (await _h.GetAsync(o.Admin, $"/api/hrm/employments/{e}/attendance-sites", Ct)).Json.GetProperty("sites");
        var one = await SitesAsync(first);
        Assert.Equal(factory, Assert.Single(one.EnumerateArray()).GetProperty("siteId").GetGuid());
        var two = (await SitesAsync(second)).EnumerateArray().ToList();
        Assert.Equal((office, "primary"), (two[0].GetProperty("siteId").GetGuid(), two[0].GetProperty("role").GetString()));
        Assert.Equal((factory, "secondary"), (two[1].GetProperty("siteId").GetGuid(), two[1].GetProperty("role").GetString()));

        var people = await _h.GetAsync(o.Admin, $"{Root}/sites/{factory}/employees", Ct);
        Assert.Equal(1, people.Json.GetProperty("primary").GetInt32());
        Assert.Equal(1, people.Json.GetProperty("secondary").GetInt32());

        // A future row may be removed; one that started is ended, never changed (database rule).
        var future = await _h.PostAsync(o.Admin, $"{Root}/sites/{office}/applicability", new { kind = "secondary", rule = unitRule, precedence = 5, validFrom = Today.AddDays(10).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) }, Ct);
        var futureId = future.Json.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await _h.PostAsync(o.Admin, $"{Root}/site-applicability/{futureId}/remove", new { rowVersion = 1 }, Ct)).Status);
        var startedId = await _h.ScalarAsync<Guid>("select id from hrm.site_applicability where site_id = $1 and employment_id = $2", Ct, office, second);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PostAsync(o.Admin, $"{Root}/site-applicability/{startedId}/remove", new { rowVersion = 1 }, Ct)).Status);
        await using var c = await _h.OwnerAsync(ct: Ct);
        Assert.Equal("ck_site_applicability_rules", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => AccessHarness.ExecAsync(c, "update hrm.site_applicability set precedence = 1 where id = $1", Ct, startedId))).ConstraintName);
        var ended = await _h.PostAsync(o.Admin, $"{Root}/site-applicability/{startedId}/end", new { validTo = Today.AddDays(1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), rowVersion = 1 }, Ct);
        Assert.True(ended.Status == HttpStatusCode.OK, ended.Body);
        var tomorrow = (await _h.GetAsync(o.Admin, $"/api/hrm/employments/{second}/attendance-sites?asOf={Day(Today.AddDays(1))}", Ct)).Json.GetProperty("sites");
        Assert.Equal(factory, Assert.Single(tomorrow.EnumerateArray()).GetProperty("siteId").GetGuid());
    }

    [Trait("Requirement", "FR-HRM-ATT-29")]
    [Fact]
    [Trait("Requirement", "FR-ADM-USR-03")]
    public async Task FR_ADM_USR_03_S199_a_temporary_site_whose_returned_request_was_cancelled_is_a_draft_that_can_be_sent_anew()
    {
        var o = await OrgAsync();
        var supervisor = await _h.UserAsync(Ct);
        await _h.AssignAsync(supervisor, await _h.RoleAsync(Ct, ["hrm.attendance_sites.temporary", "hrm.geo_fences.manage"], [("*", "all")]), null, Today.AddDays(-1), null, Ct);
        var made = await _h.PostAsync(supervisor, Root + "/sites", new { companyId = o.Company, locationId = await LocationAsync(o), kind = "temporary_field", temporary = true, expiresAt = _h.Clock.UtcNow.AddDays(3) }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var site = made.Json.GetProperty("id").GetGuid();
        await FenceAsync(o, site, Circle(24.9m, 67.2m, 300m));
        async Task<Guid> SendAsync()
        {
            var sent = await _h.PostAsync(supervisor, $"{Root}/sites/{site}/activate", new { rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.attendance_sites where id = $1", Ct, site) }, Ct);
            Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
            return sent.Json.GetProperty("workflowInstanceId").GetGuid();
        }

        var first = await SendAsync();
        await ReturnedRequestSupport.ReturnThenCancelAsync(_h, o.Admin, first, Ct);
        Assert.Equal("draft", await _h.ScalarAsync<string>("select status from hrm.attendance_sites where id = $1", Ct, site));
        Assert.NotEqual(first, await SendAsync());
    }

    [Fact]
    public async Task FR_HRM_ATT_29_FR_XM_32_a_temporary_site_waits_for_someone_elses_approval_and_expires()
    {
        var o = await OrgAsync();
        var supervisor = await _h.UserAsync(Ct);
        await _h.AssignAsync(supervisor, await _h.RoleAsync(Ct, ["hrm.attendance_sites.temporary", "hrm.geo_fences.manage"], [("*", "all")]), null, Today.AddDays(-1), null, Ct);
        var expires = _h.Clock.UtcNow.AddDays(3);

        // Only the temporary right: a permanent site is refused, a temporary one needs its expiry.
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(supervisor, Root + "/sites", new { companyId = o.Company, locationId = await LocationAsync(o), kind = "temporary_field" }, Ct)).Status);
        var noExpiry = await _h.PostAsync(supervisor, Root + "/sites", new { companyId = o.Company, locationId = await LocationAsync(o), kind = "temporary_field", temporary = true }, Ct);
        Assert.Contains("errors.hrm.site.expiry_required", noExpiry.Body, StringComparison.Ordinal);
        var made = await _h.PostAsync(supervisor, Root + "/sites", new { companyId = o.Company, locationId = await LocationAsync(o), kind = "temporary_field", temporary = true, expiresAt = expires }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var site = made.Json.GetProperty("id").GetGuid();
        await FenceAsync(o, site, Circle(24.9m, 67.2m, 300m));

        // On by default: the supervisor's activation waits for approval; the supervisor can never approve it.
        var sent = await _h.PostAsync(supervisor, $"{Root}/sites/{site}/activate", new { rowVersion = 1 }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        Assert.Equal("pending", sent.Json.GetProperty("status").GetString());
        var instance = sent.Json.GetProperty("workflowInstanceId").GetGuid();
        var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' limit 1", Ct, instance);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(supervisor, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
        var approved = await _h.PostAsync(o.Admin, $"/api/wf/tasks/{task}/approve", new { comment = "ok" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal("active", await _h.ScalarAsync<string>("select status from hrm.attendance_sites where id = $1", Ct, site));

        // After its expiry the job deactivates it.
        _h.Clock.Advance(TimeSpan.FromDays(4));
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await rig.QueueAsync("hrm.site_expiry", ct: Ct);
        await rig.RunUntilIdleAsync(rig.Worker(), Ct);
        Assert.Equal("inactive", await _h.ScalarAsync<string>("select status from hrm.attendance_sites where id = $1", Ct, site));
        Assert.Equal("expired", await _h.ScalarAsync<string>("select end_reason from hrm.attendance_sites where id = $1", Ct, site));
    }

    [Trait("Requirement", "FR-HRM-ATT-35")]
    [Fact]
    public async Task FR_HRM_ATT_35_44_the_location_policy_type_is_registered_and_checked_beyond_its_schema()
    {
        var o = await OrgAsync();
        var types = await _h.GetAsync(o.Admin, "/api/hrm/policy-types", Ct);
        Assert.True(types.Status == HttpStatusCode.OK, types.Body);
        Assert.Contains("attendance_location", types.Body, StringComparison.Ordinal);
        var parameters = new
        {
            mode = "A", accuracyThresholdM = 50, defaultRadiusM = 100, toleranceM = 10, allowedEventTypes = new[] { "in", "out" }, offlineAllowed = false, photoRequired = false,
            reasonMandatory = true, mockLocation = "flag", remoteWork = true, exceptionRoutes = Array.Empty<object>(), exceptionTypes = Array.Empty<object>(),
        };
        var made = await _h.PostAsync(o.Admin, "/api/hrm/policies", new { companyId = o.Company, policyType = "attendance_location", code = "LOC" + Guid.NewGuid().ToString("N")[..6], name = new { en = "Remote", ur = "دور" }, parameters }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, made.Status);
        Assert.Contains("errors.hrm.policy.attendance_location.remote_mode", made.Body, StringComparison.Ordinal);
    }
}
